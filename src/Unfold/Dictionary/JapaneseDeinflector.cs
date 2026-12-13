using System;
using System.Collections.Generic;

namespace Unfold.Dictionary;

/// <summary>
/// Rule based breadth first suffix deinflector. Grammatical rules strip one
/// inflection and land either on a dictionary form (final POS bits) or on an
/// intermediate stem state; stem rules then resolve stems to dictionary forms.
/// </summary>
public static class JapaneseDeinflector
{
    private const int MaxDepth = 6;
    private const int MaxCandidates = 64;
    private const string SuruSuffix = "する";

    // Column order inside each godan row: u, a, i, e, o.
    private const int U = 0;
    private const int A = 1;
    private const int I = 2;
    private const int E = 3;
    private const int O = 4;

    private static readonly string[] GodanRows =
    {
        "うわいえお", "くかきけこ", "ぐがぎげご", "すさしせそ", "つたちてと",
        "ぬなにねの", "ぶばびべぼ", "むまみめも", "るらりれろ",
    };

    // Te and ta forms share the same sound change stems; only the final kana differs.
    private static readonly (string Stem, bool Voiced, string Lemma, State Pos)[] TeStems =
    {
        ("", false, "る", State.Ichidan),
        ("っ", false, "う", State.Godan),
        ("い", false, "く", State.Godan),
        ("い", true, "ぐ", State.Godan),
        ("し", false, "す", State.Godan),
        ("っ", false, "つ", State.Godan),
        ("ん", true, "ぬ", State.Godan),
        ("ん", true, "ぶ", State.Godan),
        ("ん", true, "む", State.Godan),
        ("っ", false, "る", State.Godan),
        ("いっ", false, "いく", State.Godan),
        ("行っ", false, "行く", State.Godan),
        ("し", false, "する", State.Suru),
        ("き", false, "くる", State.Kuru),
        ("来", false, "来る", State.Kuru),
    };

    private static readonly Rule[] Rules = BuildRules();

    [Flags]
    private enum State : uint
    {
        Ichidan = (uint)DictionaryPosMask.IchidanVerb,
        Godan = (uint)DictionaryPosMask.GodanVerb,
        IAdjective = (uint)DictionaryPosMask.IAdjective,
        Kuru = (uint)DictionaryPosMask.KuruVerb,
        Suru = (uint)DictionaryPosMask.SuruVerb,
        FinalPos = Ichidan | Godan | IAdjective | Kuru | Suru,

        TeForm = 1u << 16,
        TaForm = 1u << 17,
        MasuStem = 1u << 18,
        NegativeStem = 1u << 19,
        Conditional = 1u << 20,
        Adverbial = 1u << 21,

        // Only the raw surface carries this; it gates rules for word final inflections.
        Initial = 1u << 22,
    }

    /// <param name="Reason">Null for stem resolution, which completes the previous rule rather than adding a grammatical step.</param>
    private readonly record struct Rule(string Inflected, string Lemma, State From, State To, string? Reason);

    private readonly record struct Item(string Text, State State, string[] Reasons);

    public static IReadOnlyList<DeinflectCandidate> Deinflect(string surface)
    {
        var normalized = DictionaryTextNormalizer.NormalizeKey(surface);
        if (normalized.Length == 0)
        {
            return Array.Empty<DeinflectCandidate>();
        }

        var results = new List<DeinflectCandidate> { new(normalized, 0, Array.Empty<string>()) };
        var visited = new HashSet<(string, State)> { (normalized, State.Initial) };
        var queue = new Queue<Item>();
        queue.Enqueue(new Item(normalized, State.Initial, Array.Empty<string>()));

        while (queue.Count > 0)
        {
            var item = queue.Dequeue();
            var folded = DictionaryTextNormalizer.KatakanaToHiragana(item.Text);

            foreach (var rule in Rules)
            {
                if ((rule.From & item.State) == 0 || !EndsWith(item.Text, folded, rule.Inflected))
                {
                    continue;
                }

                var prefixLength = item.Text.Length - rule.Inflected.Length;
                if (prefixLength + rule.Lemma.Length == 0)
                {
                    continue;
                }

                var reasons = item.Reasons;
                if (rule.Reason is not null)
                {
                    if (reasons.Length >= MaxDepth || Array.IndexOf(reasons, rule.Reason) >= 0)
                    {
                        continue;
                    }

                    reasons = Append(reasons, rule.Reason);
                }

                var lemma = string.Concat(item.Text.AsSpan(0, prefixLength), rule.Lemma);
                if (!visited.Add((lemma, rule.To)))
                {
                    continue;
                }

                var finalPos = rule.To & State.FinalPos;
                if (finalPos != 0)
                {
                    results.Add(new DeinflectCandidate(lemma, (uint)finalPos, reasons));
                    if (results.Count == MaxCandidates)
                    {
                        return results;
                    }

                    // Suru nouns are stored without する (勉強, not 勉強する), so the bare noun is
                    // also a candidate, restricted to entries tagged as taking する.
                    if ((finalPos & State.Suru) != 0 && lemma.Length > SuruSuffix.Length
                        && lemma.EndsWith(SuruSuffix, StringComparison.Ordinal))
                    {
                        results.Add(new DeinflectCandidate(lemma[..^SuruSuffix.Length], (uint)State.Suru, reasons));
                        if (results.Count == MaxCandidates)
                        {
                            return results;
                        }
                    }
                }

                queue.Enqueue(new Item(lemma, rule.To, reasons));
            }
        }

        return results;
    }

    // Folding is length preserving, so a match on either form keeps the original prefix intact.
    private static bool EndsWith(string text, string folded, string suffix) =>
        text.EndsWith(suffix, StringComparison.Ordinal) || folded.EndsWith(suffix, StringComparison.Ordinal);

    private static string[] Append(string[] reasons, string reason)
    {
        var next = new string[reasons.Length + 1];
        reasons.CopyTo(next, 0);
        next[^1] = reason;
        return next;
    }

    private static Rule[] BuildRules()
    {
        var rules = new List<Rule>();

        void Add(string inflected, string lemma, State from, State to, string? reason) =>
            rules.Add(new Rule(inflected, lemma, from, to, reason));

        void AddGodanRow(int column, string ending, State from, string? reason)
        {
            foreach (var row in GodanRows)
            {
                Add(row[column] + ending, row[U].ToString(), from, State.Godan, reason);
            }
        }

        const State verbForm = State.Ichidan | State.Initial;
        const State godanForm = State.Godan | State.Initial;
        const State adjectiveForm = State.IAdjective | State.Initial;

        // Stem resolution.
        Add("", "る", State.NegativeStem | State.MasuStem, State.Ichidan, null);
        Add("来", "来る", State.NegativeStem | State.MasuStem, State.Kuru, null);

        AddGodanRow(A, "", State.NegativeStem, null);
        Add("し", "する", State.NegativeStem, State.Suru, null);
        Add("さ", "する", State.NegativeStem, State.Suru, null);
        Add("せ", "する", State.NegativeStem, State.Suru, null);
        Add("こ", "くる", State.NegativeStem, State.Kuru, null);

        AddGodanRow(I, "", State.MasuStem, null);
        Add("し", "する", State.MasuStem, State.Suru, null);
        Add("き", "くる", State.MasuStem, State.Kuru, null);

        AddGodanRow(E, "", State.Conditional, null);
        Add("れ", "る", State.Conditional, State.Ichidan, null);
        Add("けれ", "い", State.Conditional, State.IAdjective, null);
        Add("よけれ", "いい", State.Conditional, State.IAdjective, null);
        Add("すれ", "する", State.Conditional, State.Suru, null);
        Add("くれ", "くる", State.Conditional, State.Kuru, null);
        Add("来れ", "来る", State.Conditional, State.Kuru, null);

        Add("く", "い", State.Adverbial, State.IAdjective, null);
        Add("よく", "いい", State.Adverbial, State.IAdjective, null);

        foreach (var (stem, voiced, lemma, pos) in TeStems)
        {
            Add(stem + (voiced ? "で" : "て"), lemma, State.TeForm, pos, null);
            Add(stem + (voiced ? "だ" : "た"), lemma, State.TaForm, pos, null);
        }

        // Adjective te and past forms contract from the adverbial く form.
        Add("くて", "く", State.TeForm, State.Adverbial, null);
        Add("かった", "く", State.TaForm, State.Adverbial, null);

        // Surface entry into intermediate states.
        Add("て", "て", State.Initial, State.TeForm, "te-form");
        Add("で", "で", State.Initial, State.TeForm, "te-form");
        Add("た", "た", State.Initial, State.TaForm, "past");
        Add("だ", "だ", State.Initial, State.TaForm, "past");
        Add("く", "く", State.Initial, State.Adverbial, "adverbial");

        Add("ます", "", State.Initial, State.MasuStem, "polite");
        Add("ました", "", State.Initial, State.MasuStem, "polite past");
        Add("ません", "", State.Initial, State.MasuStem, "polite negative");
        Add("ませんでした", "", State.Initial, State.MasuStem, "polite past negative");
        Add("ましょう", "", State.Initial, State.MasuStem, "polite volitional");
        Add("まして", "", State.Initial, State.MasuStem, "polite te-form");

        // ない attaches to verb negative stems and to the adjective く form.
        Add("ない", "", adjectiveForm, State.NegativeStem | State.Adverbial, "negative");
        Add("ぬ", "", State.Initial, State.NegativeStem, "negative");
        Add("ん", "", State.Initial, State.NegativeStem, "negative");
        Add("ず", "", State.Initial, State.NegativeStem, "negative");
        Add("ずに", "", State.Initial, State.NegativeStem, "negative");

        Add("られる", "", verbForm, State.NegativeStem, "passive/potential");
        Add("れる", "", verbForm, State.NegativeStem, "passive");
        Add("させる", "", verbForm, State.NegativeStem, "causative");
        Add("せる", "", verbForm, State.NegativeStem, "causative");
        Add("される", "", verbForm, State.NegativeStem, "causative-passive");
        AddGodanRow(E, "る", verbForm, "potential");

        Add("よう", "る", State.Initial, State.Ichidan, "volitional");
        AddGodanRow(O, "う", State.Initial, "volitional");
        Add("しよう", "する", State.Initial, State.Suru, "volitional");
        Add("こよう", "くる", State.Initial, State.Kuru, "volitional");
        Add("来よう", "来る", State.Initial, State.Kuru, "volitional");

        Add("ろ", "る", State.Initial, State.Ichidan, "imperative");
        Add("よ", "る", State.Initial, State.Ichidan, "imperative");
        AddGodanRow(E, "", State.Initial, "imperative");
        Add("しろ", "する", State.Initial, State.Suru, "imperative");
        Add("せよ", "する", State.Initial, State.Suru, "imperative");
        Add("こい", "くる", State.Initial, State.Kuru, "imperative");
        Add("来い", "来る", State.Initial, State.Kuru, "imperative");

        Add("ば", "", State.Initial, State.Conditional, "provisional");
        Add("たら", "た", State.Initial, State.TaForm, "conditional");
        Add("だら", "だ", State.Initial, State.TaForm, "conditional");
        Add("たり", "た", State.Initial, State.TaForm, "alternative");
        Add("だり", "だ", State.Initial, State.TaForm, "alternative");

        Add("たい", "", adjectiveForm, State.MasuStem, "desire");
        Add("たがる", "", godanForm, State.MasuStem, "desire");
        Add("すぎる", "", verbForm, State.MasuStem, "excess");
        Add("すぎる", "い", verbForm, State.IAdjective, "excess");
        Add("そう", "", State.Initial, State.MasuStem, "appearance");
        Add("そう", "い", State.Initial, State.IAdjective, "appearance");
        Add("さ", "い", State.Initial, State.IAdjective, "noun form");

        // Te-form auxiliaries conjugate on their own, so they accept their own dictionary form state.
        Add("いる", "", verbForm, State.TeForm, "progressive");
        Add("てる", "て", verbForm, State.TeForm, "progressive");
        Add("でる", "で", verbForm, State.TeForm, "progressive");
        Add("しまう", "", godanForm, State.TeForm, "completion");
        Add("ちゃう", "て", godanForm, State.TeForm, "completion");
        Add("じゃう", "で", godanForm, State.TeForm, "completion");
        Add("おく", "", godanForm, State.TeForm, "preparation");
        Add("とく", "て", godanForm, State.TeForm, "preparation");
        Add("どく", "で", godanForm, State.TeForm, "preparation");
        Add("みる", "", verbForm, State.TeForm, "attempt");
        Add("くる", "", State.Kuru | State.Initial, State.TeForm, "coming");
        Add("来る", "", State.Kuru | State.Initial, State.TeForm, "coming");
        Add("いく", "", godanForm, State.TeForm, "going");
        Add("行く", "", godanForm, State.TeForm, "going");

        return rules.ToArray();
    }
}
