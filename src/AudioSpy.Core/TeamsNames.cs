namespace AudioSpy.Core;

/// <summary>
/// Puts Teams' names on AudioSpy's own words. Teams knows who is talking because it gets each person's sound
/// separately, but its captions arrive late and are worded differently. So each caption is lined up with the
/// words recognised at about that time, and every sentence goes to the person whose captions match it.
/// </summary>
public static class TeamsNames
{
    /// <summary>A caption can appear this many seconds after the words were spoken.</summary>
    const double LongestDelay = 8;

    /// <summary>Someone credited with some of the words. Voice is their detected voice, if one is clearly theirs.</summary>
    public sealed record Person(string Name, int? Voice, bool Shared);

    /// <param name="voice">The detected voice of each word.</param>
    /// <returns>An id for each word, and who the "teams" ids are. Words that no caption explains keep their voice's id.</returns>
    public static (string[] Ids, Dictionary<string, Person> People) Assign(IReadOnlyList<Word> words, IReadOnlyList<int> voice, IReadOnlyList<Caption> captions, Func<int, string> idOf)
    {
        var said = Match(words, captions);
        var votes = Enumerable.Range(0, words.Count).Where(i => said[i] is not null).GroupBy(i => voice[i])
            .ToDictionary(g => g.Key, g => g.GroupBy(i => said[i]!).Select(n => (Name: n.Key, Count: n.Count())).OrderByDescending(n => n.Count).ToList());
        // Whose voice is it? Only when enough words agree.
        var nameOf = votes.Where(v => v.Value.Sum(n => n.Count) >= 8 && v.Value[0].Count >= 0.6 * v.Value.Sum(n => n.Count)).ToDictionary(v => v.Key, v => v.Value[0]);
        // A meeting room signs in under one name. If several voices each say a good part of it, they stay apart.
        var shared = nameOf.GroupBy(v => v.Value.Name).Where(g => g.Count(v => v.Value.Count >= Math.Max(30, 0.2 * g.Sum(x => x.Value.Count))) > 1).Select(g => g.Key).ToHashSet();

        var who = new string?[words.Count];
        foreach (var (from, count) in TurnBuilder.Sentences(words))
        {
            var known = Enumerable.Range(from, count).Where(i => said[i] is not null).ToList();
            var top = known.GroupBy(i => said[i]!).MaxBy(g => g.Count());
            for (var i = from; i < from + count; i++)
                who[i] = top is null || known.Count < 0.4 * count ? nameOf.GetValueOrDefault(voice[i]).Name
                    : top.Count() >= 0.75 * known.Count ? top.Key
                    : said[known.MinBy(k => Math.Abs(k - i))]; // two people in one sentence: split it where the captions do
        }

        var ids = new string[words.Count];
        var people = new Dictionary<string, Person>();
        var order = new List<string>();
        for (var i = 0; i < words.Count; i++)
        {
            if (who[i] is not { } name) { ids[i] = idOf(voice[i]); continue; }
            if (!order.Contains(name)) order.Add(name);
            var isShared = shared.Contains(name);
            ids[i] = $"teams{order.IndexOf(name)}" + (isShared ? $"v{voice[i]}" : "");
            if (people.ContainsKey(ids[i])) continue;
            var best = nameOf.Where(v => v.Value.Name == name && v.Value.Count >= 30).OrderByDescending(v => v.Value.Count).Select(v => (int?)v.Key).FirstOrDefault();
            people[ids[i]] = isShared
                ? new($"{name}, voice {people.Values.Count(p => p.Shared && p.Name.StartsWith(name + ", voice ")) + 1}", voice[i], true)
                : new(name, best, false);
        }
        return (ids, people);
    }

    /// <summary>For each word, the name on the caption that matches it best, if any.</summary>
    static string?[] Match(IReadOnlyList<Word> words, IReadOnlyList<Caption> captions)
    {
        var plain = words.Select(w => TurnBuilder.Plain(w.Text)).ToArray();
        var starts = words.Select(w => w.Start).ToArray();
        var best = new (double Score, string? Name)[words.Count];
        foreach (var c in captions)
        {
            var text = CaptionLog.Words(c.Text);
            if (text.Length == 0) continue;
            if (text.Length == 1) { Lone(c, text[0]); continue; }
            int from = First(starts, c.First - LongestDelay), to = First(starts, c.Last + 0.5);
            var pairs = CommonWords(text, plain.AsSpan(from, to - from));
            if (pairs.Count < Math.Max(2, 0.5 * text.Length)) continue;
            for (int a = 0, b; a < pairs.Count; a = b)
            {
                for (b = a + 1; b < pairs.Count && pairs[b].A == pairs[b - 1].A + 1 && pairs[b].B == pairs[b - 1].B + 1; b++) { }
                if (b - a < 2 && text.Length > 2) continue; // single common words match by chance
                for (var i = a; i < b; i++)
                    if ((b - a) * (double)pairs.Count / text.Length is var score && score > best[from + pairs[i].B].Score) best[from + pairs[i].B] = (score, c.Name);
            }
        }
        return [.. best.Select(b => b.Name)];

        // A lone "no" counts only if it was said once around then, and nobody else has the same caption.
        void Lone(Caption c, string word)
        {
            int from = First(starts, c.First - LongestDelay), to = First(starts, c.Last + 0.5);
            var at = Array.IndexOf(plain, word, from, to - from);
            if (at < 0 || Array.IndexOf(plain, word, at + 1, to - at - 1) >= 0 || best[at].Name is not null) return;
            if (captions.Any(o => o.Name != c.Name && o.First < c.Last + LongestDelay && o.Last > c.First - LongestDelay && CaptionLog.Words(o.Text).Contains(word))) return;
            best[at] = (0.5, c.Name);
        }

        static int First(double[] sorted, double value) { var i = Array.BinarySearch(sorted, value); return i < 0 ? ~i : i; }
    }

    /// <summary>Longest common run of words in order, allowing gaps where either side differs.</summary>
    static List<(int A, int B)> CommonWords(string[] a, ReadOnlySpan<string> b)
    {
        var length = new int[a.Length + 1, b.Length + 1];
        for (var i = a.Length - 1; i >= 0; i--)
            for (var j = b.Length - 1; j >= 0; j--)
                length[i, j] = a[i] == b[j] ? length[i + 1, j + 1] + 1 : Math.Max(length[i + 1, j], length[i, j + 1]);
        var pairs = new List<(int, int)>();
        for (int i = 0, j = 0; i < a.Length && j < b.Length;)
            if (a[i] == b[j]) pairs.Add((i++, j++));
            else if (length[i + 1, j] >= length[i, j + 1]) i++;
            else j++;
        return pairs;
    }

    /// <summary>True if two names share a word, as "Susan" and "Smith, Susan" do.</summary>
    public static bool Alike(string a, string b) => a.Split([' ', ',', '.', '-', '(', ')'], StringSplitOptions.RemoveEmptyEntries)
        .Intersect(b.Split([' ', ',', '.', '-', '(', ')'], StringSplitOptions.RemoveEmptyEntries), StringComparer.CurrentCultureIgnoreCase).Any(w => w.Length > 1);
}
