using System.Text;

namespace Stavefall.App.Controls;

/// <summary>
/// Lightweight, zero-dependency Arabic contextual shaper (Unicode Presentation Forms-B + Lam-Alef ligatures)
/// and visual BiDi run reorderer for SkiaSharp <see cref="SkiaSharp.SKTextBlob"/> rendering.
/// </summary>
internal static class SkiaTextShaper
{
    private const char LeftToRightIsolate = '\u2066';
    private const char RightToLeftIsolate = '\u2067';
    private const char FirstStrongIsolate = '\u2068';
    private const char PopDirectionalIsolate = '\u2069';
    private const char LeftToRightMark = '\u200E';
    private const char RightToLeftMark = '\u200F';

    private readonly record struct ArabicGlyphForms(char Isolated, char Final, char Initial, char Medial)
    {
        public bool JoinsRight => Final != '\0';
        public bool JoinsLeft => Initial != '\0';
    }

    // Standard Arabic block U+0621..U+064A mapped to Unicode Presentation Forms-B (U+FE80..U+FEF4).
    private static readonly ArabicGlyphForms[] ArabicTable =
    [
        new('\uFE80', '\0', '\0', '\0'),         // 0x0621 ء HAMZA
        new('\uFE81', '\uFE82', '\0', '\0'),     // 0x0622 آ ALEF WITH MADDA ABOVE
        new('\uFE83', '\uFE84', '\0', '\0'),     // 0x0623 أ ALEF WITH HAMZA ABOVE
        new('\uFE85', '\uFE86', '\0', '\0'),     // 0x0624 ؤ WAW WITH HAMZA ABOVE
        new('\uFE87', '\uFE88', '\0', '\0'),     // 0x0625 إ ALEF WITH HAMZA BELOW
        new('\uFE89', '\uFE8A', '\uFE8B', '\uFE8C'), // 0x0626 ئ YEH WITH HAMZA ABOVE
        new('\uFE8D', '\uFE8E', '\0', '\0'),     // 0x0627 ا ALEF
        new('\uFE8F', '\uFE90', '\uFE91', '\uFE92'), // 0x0628 ب BEH
        new('\uFE93', '\uFE94', '\0', '\0'),     // 0x0629 ة TEH MARBUTA
        new('\uFE95', '\uFE96', '\uFE97', '\uFE98'), // 0x062A ت TEH
        new('\uFE99', '\uFE9A', '\uFE9B', '\uFE9C'), // 0x062B ث THEH
        new('\uFE9D', '\uFE9E', '\uFE9F', '\uFEA0'), // 0x062C ج JEEM
        new('\uFEA1', '\uFEA2', '\uFEA3', '\uFEA4'), // 0x062D ح HAH
        new('\uFEA5', '\uFEA6', '\uFEA7', '\uFEA8'), // 0x062E خ KHAH
        new('\uFEA9', '\uFEAA', '\0', '\0'),     // 0x062F د DAL
        new('\uFEAB', '\uFEAC', '\0', '\0'),     // 0x0630 ذ THAL
        new('\uFEAD', '\uFEAE', '\0', '\0'),     // 0x0631 ر REH
        new('\uFEAF', '\uFEB0', '\0', '\0'),     // 0x0632 ز ZAIN
        new('\uFEB1', '\uFEB2', '\uFEB3', '\uFEB4'), // 0x0633 س SEEN
        new('\uFEB5', '\uFEB6', '\uFEB7', '\uFEB8'), // 0x0634 ش SHEEN
        new('\uFEB9', '\uFEBA', '\uFEBB', '\uFEBC'), // 0x0635 ص SAD
        new('\uFEBD', '\uFEBE', '\uFEBF', '\uFEC0'), // 0x0636 ض DAD
        new('\uFEC1', '\uFEC2', '\uFEC3', '\uFEC4'), // 0x0637 ط TAH
        new('\uFEC5', '\uFEC6', '\uFEC7', '\uFEC8'), // 0x0638 ظ ZAH
        new('\uFEC9', '\uFECA', '\uFECB', '\uFECC'), // 0x0639 ع AIN
        new('\uFECD', '\uFECE', '\uFECF', '\uFED0'), // 0x063A غ GHAIN
        default,                                 // 0x063B
        default,                                 // 0x063C
        default,                                 // 0x063D
        default,                                 // 0x063E
        default,                                 // 0x063F
        new('\u0640', '\u0640', '\u0640', '\u0640'), // 0x0640 ـ TATWEEL
        new('\uFED1', '\uFED2', '\uFED3', '\uFED4'), // 0x0641 ف FEH
        new('\uFED5', '\uFED6', '\uFED7', '\uFED8'), // 0x0642 ق QAF
        new('\uFED9', '\uFEDA', '\uFEDB', '\uFEDC'), // 0x0643 ك KAF
        new('\uFEDD', '\uFEDE', '\uFEDF', '\uFEE0'), // 0x0644 ل LAM
        new('\uFEE1', '\uFEE2', '\uFEE3', '\uFEE4'), // 0x0645 م MEEM
        new('\uFEE5', '\uFEE6', '\uFEE7', '\uFEE8'), // 0x0646 ن NOON
        new('\uFEE9', '\uFEEA', '\uFEEB', '\uFEEC'), // 0x0647 ه HEH
        new('\uFEED', '\uFEEE', '\0', '\0'),     // 0x0648 و WAW
        new('\uFEEF', '\uFEF0', '\0', '\0'),     // 0x0649 ى ALEF MAKSURA
        new('\uFEF1', '\uFEF2', '\uFEF3', '\uFEF4')  // 0x064A ي YEH
    ];

    /// <summary>Returns <see langword="true"/> when <paramref name="text"/> contains RTL characters or BiDi control marks.</summary>
    public static bool RequiresShapingOrBidi(string text)
    {
        for (int i = 0; i < text.Length; i++)
        {
            char ch = text[i];
            if (IsRtlChar(ch) || IsBidiControl(ch))
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>
    /// Shapes Arabic contextual forms (including Lam-Alef ligatures), strips invisible BiDi control marks,
    /// and reorders RTL paragraphs into visual left-to-right order for Skia text blob emission.
    /// </summary>
    public static string PrepareForSkia(string text)
    {
        if (string.IsNullOrEmpty(text) || !RequiresShapingOrBidi(text))
        {
            return text;
        }

        string shaped = ShapeArabic(text);
        if (!IsRtlParagraph(shaped))
        {
            return StripBidiControls(shaped);
        }

        return ReorderRtlParagraphToVisual(shaped);
    }

    internal static string ShapeArabic(string input)
    {
        var sb = new StringBuilder(input.Length);
        int i = 0;
        while (i < input.Length)
        {
            char ch = input[i];
            if (IsArabicDiacritic(ch))
            {
                // Raw SKTextBlob lacks GPOS mark attachment; skip non-spacing harakat so cursive strokes stay seamless.
                i++;
                continue;
            }

            if (TryGetArabicForms(ch, out ArabicGlyphForms forms))
            {
                bool prevJoinsLeft = PreviousNonTransparentJoinsLeft(input, i);

                // Check mandatory Lam-Alef ligatures (U+0644 + optional diacritics + U+0622/0623/0625/0627).
                if (ch == '\u0644' && TryFindNextNonTransparent(input, i + 1, out int nextIdx, out char nextCh)
                    && TryGetLamAlefLigature(nextCh, prevJoinsLeft, out char ligature))
                {
                    sb.Append(ligature);
                    i = nextIdx + 1;
                    continue;
                }

                bool nextJoinsRight = NextNonTransparentJoinsRight(input, i);
                bool connectPrev = prevJoinsLeft && forms.JoinsRight;
                bool connectNext = nextJoinsRight && forms.JoinsLeft;

                char glyph = (connectPrev, connectNext) switch
                {
                    (true, true) => forms.Medial,
                    (true, false) => forms.Final,
                    (false, true) => forms.Initial,
                    _ => forms.Isolated
                };
                sb.Append(glyph);
                i++;
                continue;
            }

            sb.Append(ch);
            i++;
        }
        return sb.ToString();
    }

    private static string ReorderRtlParagraphToVisual(string shaped)
    {
        var runs = new List<(string Text, bool IsRtl)>(8);
        var current = new StringBuilder(shaped.Length);
        int i = 0;

        void FlushRtlBuffer()
        {
            if (current.Length == 0)
            {
                return;
            }
            var rev = new StringBuilder(current.Length);
            for (int k = current.Length - 1; k >= 0; k--)
            {
                rev.Append(MirrorBracket(current[k]));
            }
            runs.Add((rev.ToString(), true));
            current.Clear();
        }

        while (i < shaped.Length)
        {
            char ch = shaped[i];

            // Explicit Left-To-Right Isolate (U+2066 .. U+2069): keep inner sequence intact as an LTR run.
            if (ch == LeftToRightIsolate)
            {
                FlushRtlBuffer();
                int start = i + 1;
                int depth = 1;
                int end = start;
                while (end < shaped.Length && depth > 0)
                {
                    char c = shaped[end];
                    if (c is LeftToRightIsolate or RightToLeftIsolate or FirstStrongIsolate)
                    {
                        depth++;
                    }
                    else if (c == PopDirectionalIsolate)
                    {
                        depth--;
                        if (depth == 0)
                        {
                            break;
                        }
                    }
                    end++;
                }
                string inner = StripBidiControls(shaped.Substring(start, end - start));
                if (inner.Length > 0)
                {
                    runs.Add((inner, false));
                }
                i = end < shaped.Length ? end + 1 : shaped.Length;
                continue;
            }

            if (IsBidiControl(ch))
            {
                i++;
                continue;
            }

            // Implicit LTR run (Latin letters or Western digits, including internal numeric/note connectors like "1 / 4", "C#4", "97.6%").
            if (IsStrongLtrOrDigit(ch))
            {
                FlushRtlBuffer();
                int start = i;
                int lastStrong = i;
                i++;
                while (i < shaped.Length)
                {
                    char c = shaped[i];
                    if (IsStrongLtrOrDigit(c))
                    {
                        lastStrong = i;
                        i++;
                    }
                    else if (IsLtrRunConnector(c))
                    {
                        // Keep connector (e.g. " / ", "#", ".", ":", "%") only if another LTR/digit follows before any RTL char.
                        if (c == '%' && lastStrong == i - 1)
                        {
                            lastStrong = i;
                            i++;
                        }
                        else if (HasUpcomingLtrBeforeRtl(shaped, i + 1))
                        {
                            i++;
                        }
                        else
                        {
                            break;
                        }
                    }
                    else
                    {
                        break;
                    }
                }
                int len = (lastStrong - start) + 1;
                runs.Add((shaped.Substring(start, len), false));
                i = start + len;
                continue;
            }

            current.Append(ch);
            i++;
        }

        FlushRtlBuffer();

        var visual = new StringBuilder(shaped.Length);
        for (int r = runs.Count - 1; r >= 0; r--)
        {
            visual.Append(runs[r].Text);
        }
        return visual.ToString();
    }

    private static bool HasUpcomingLtrBeforeRtl(string s, int startIndex)
    {
        for (int i = startIndex; i < s.Length; i++)
        {
            char c = s[i];
            if (IsStrongLtrOrDigit(c))
            {
                return true;
            }
            if (IsRtlChar(c) || IsBidiControl(c) || !IsLtrRunConnector(c))
            {
                return false;
            }
        }
        return false;
    }

    private static bool IsRtlParagraph(string text)
    {
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (IsBidiControl(c))
            {
                continue;
            }
            if (IsRtlChar(c))
            {
                return true;
            }
            if (IsStrongLtrLetter(c))
            {
                return false;
            }
        }
        return false;
    }

    private static string StripBidiControls(string text)
    {
        bool any = false;
        for (int i = 0; i < text.Length; i++)
        {
            if (IsBidiControl(text[i]))
            {
                any = true;
                break;
            }
        }
        if (!any)
        {
            return text;
        }
        var sb = new StringBuilder(text.Length);
        for (int i = 0; i < text.Length; i++)
        {
            if (!IsBidiControl(text[i]))
            {
                sb.Append(text[i]);
            }
        }
        return sb.ToString();
    }

    private static bool TryGetArabicForms(char ch, out ArabicGlyphForms forms)
    {
        int idx = ch - '\u0621';
        if ((uint)idx < (uint)ArabicTable.Length)
        {
            forms = ArabicTable[idx];
            return forms.Isolated != '\0';
        }
        forms = default;
        return false;
    }

    private static bool TryGetLamAlefLigature(char alefChar, bool prevJoinsLeft, out char ligature)
    {
        ligature = alefChar switch
        {
            '\u0622' => prevJoinsLeft ? '\uFEF6' : '\uFEF5',
            '\u0623' => prevJoinsLeft ? '\uFEF8' : '\uFEF7',
            '\u0625' => prevJoinsLeft ? '\uFEFA' : '\uFEF9',
            '\u0627' => prevJoinsLeft ? '\uFEFC' : '\uFEFB',
            _ => '\0'
        };
        return ligature != '\0';
    }

    private static bool PreviousNonTransparentJoinsLeft(string input, int index)
    {
        for (int i = index - 1; i >= 0; i--)
        {
            char c = input[i];
            if (IsArabicDiacritic(c))
            {
                continue;
            }
            return TryGetArabicForms(c, out ArabicGlyphForms prev) && prev.JoinsLeft;
        }
        return false;
    }

    private static bool NextNonTransparentJoinsRight(string input, int index) =>
        TryFindNextNonTransparent(input, index + 1, out _, out char next)
        && TryGetArabicForms(next, out ArabicGlyphForms forms)
        && forms.JoinsRight;

    private static bool TryFindNextNonTransparent(string input, int startIndex, out int foundIndex, out char foundChar)
    {
        for (int i = startIndex; i < input.Length; i++)
        {
            if (!IsArabicDiacritic(input[i]))
            {
                foundIndex = i;
                foundChar = input[i];
                return true;
            }
        }
        foundIndex = -1;
        foundChar = '\0';
        return false;
    }

    private static bool IsArabicDiacritic(char c) =>
        c is (>= '\u064B' and <= '\u065F') or '\u0670';

    private static bool IsRtlChar(char c) =>
        c is (>= '\u0590' and <= '\u08FF') or (>= '\uFB50' and <= '\uFDFF') or (>= '\uFE70' and <= '\uFEFF');

    private static bool IsBidiControl(char c) =>
        c is LeftToRightIsolate or RightToLeftIsolate or FirstStrongIsolate or PopDirectionalIsolate or LeftToRightMark or RightToLeftMark;

    private static bool IsStrongLtrLetter(char c) =>
        c is (>= 'A' and <= 'Z') or (>= 'a' and <= 'z');

    private static bool IsStrongLtrOrDigit(char c) =>
        IsStrongLtrLetter(c) || (c is >= '0' and <= '9');

    private static bool IsLtrRunConnector(char c) =>
        c is ' ' or '/' or '#' or '.' or ':' or '-' or '+' or '%' or '_' or '\u266D' or '\u266F';

    private static char MirrorBracket(char c) => c switch
    {
        '(' => ')',
        ')' => '(',
        '[' => ']',
        ']' => '[',
        '{' => '}',
        '}' => '{',
        '<' => '>',
        '>' => '<',
        _ => c
    };
}
