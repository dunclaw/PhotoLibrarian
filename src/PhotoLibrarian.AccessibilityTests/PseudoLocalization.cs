// Copyright (c) Duncan Lawler. All Rights Reserved.

using System.Text.RegularExpressions;

namespace PhotoLibrarian.AccessibilityTests;

internal static partial class PseudoLocalization
{
    private const string Letters = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz";
    private const string Accents = "ÀƁÇÐÉƑĜĦÎĴĶĻṀÑÖÞǪŔŠŢÛṼŴẌÝŽàƀçðéƒĝħîĵķļṁñöþǫŕšţûṽŵẍýž";

    // Match tokens before individual letters so only human-readable copy is expanded.
    [GeneratedRegex("""
        \{\{ | \}\}
        | \{ (?: (?>[^{}]+) | (?<depth>\{) | (?<-depth>\}) )* (?(depth)(?!)) \}
        | </?[A-Za-z](?:[^<>"']|"[^"]*"|'[^']*')*>
        | &(?:\#[0-9]+|\#x[0-9A-Fa-f]+|[A-Za-z][A-Za-z0-9]*);
        | && | __ | [\&_][A-Za-z]
        | [A-Za-z]
        """, RegexOptions.IgnorePatternWhitespace)]
    private static partial Regex TokensAndLetters();

    internal static string Expand(string text)
    {
        int letters = 0;
        string accented = TokensAndLetters().Replace(text, match =>
        {
            if (match.Length != 1)
                return match.Value;

            letters++;
            return Accents[Letters.IndexOf(match.Value[0])].ToString();
        });

        return letters == 0 ? text : $"[{accented} {new string('~', (letters + 2) / 3)}]";
    }
}
