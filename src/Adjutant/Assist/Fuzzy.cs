namespace Adjutant.Assist;

/// <summary>Finds names in speech: "the API gateway", "api gate way" and "api-gatway" all mean api-gateway.</summary>
public static class Fuzzy
{
    public static int Distance(string a, string b)
    {
        if (Math.Abs(a.Length - b.Length) > 3) return 9;
        Span<int> prev = stackalloc int[b.Length + 1], cur = stackalloc int[b.Length + 1];
        for (var j = 0; j <= b.Length; j++) prev[j] = j;
        for (var i = 1; i <= a.Length; i++)
        {
            cur[0] = i;
            for (var j = 1; j <= b.Length; j++) cur[j] = Math.Min(Math.Min(cur[j - 1], prev[j]) + 1, prev[j - 1] + (a[i - 1] == b[j - 1] ? 0 : 1));
            cur.CopyTo(prev);
        }
        return prev[b.Length];
    }

    public static string Flat(string s) => new([.. s.ToLowerInvariant().Where(char.IsLetterOrDigit)]);

    /// <summary>Best matches of any name inside the text; several when the text does not tell them apart.</summary>
    public static List<T> Find<T>(string text, IEnumerable<(T Item, string Name, string? Full)> names)
    {
        var words = text.ToLowerInvariant().Split([' ', ',', '?', '!', ':', ';', '"', '\'', '“', '”', '(', ')'], StringSplitOptions.RemoveEmptyEntries).Select(w => w.Trim('.')).ToArray();
        var best = 0.0;
        var hits = new List<T>();
        foreach (var (item, name, full) in names)
        {
            var target = Flat(name);
            var score = full is not null && words.Contains(full) ? 3.0 : 0;
            for (var len = 1; len <= Math.Min(4, words.Length) && score < 2; len++)
                for (var i = 0; i + len <= words.Length; i++)
                {
                    var said = Flat(string.Concat(words[i..(i + len)]));
                    if (said.Length == 0) continue;
                    // Longer names win ties, so "shop api" prefers shop-api to api.
                    if (said == target) score = Math.Max(score, 1 + target.Length / 100.0);
                    else if (target.Length >= 5 && said.Length >= 4 && Distance(said, target) <= target.Length / 5) score = Math.Max(score, 0.6 + target.Length / 1000.0);
                }
            if (score <= 0) continue;
            if (score > best + 1e-9) { best = score; hits.Clear(); }
            if (score >= best - 1e-9) hits.Add(item);
        }
        return hits;
    }
}
