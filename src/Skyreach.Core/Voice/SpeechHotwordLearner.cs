using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Skyreach.Core.Diagnostics;

namespace Skyreach.Core.Voice;

/// <summary>
/// Compares a local preview transcript against the cloud model's transcript for the same utterance
/// and safely learns missing technical hotwords (1st hit) and recurring misrecognition rules (2nd hit)
/// into stt-hotwords.txt without ever overwriting user-authored lines.
/// </summary>
public static partial class SpeechHotwordLearner
{
    public const int PromotionThreshold = 2;
    public const int MaxAutoHotwords = 100;
    public const int MaxAutoReplacements = 80;
    public const float AutoHotwordScore = 2.5f;

    internal const string AutoHotwordsHeader = "# --- 自动学习热词（可随时删改，行首加 # 可屏蔽） ---";
    internal const string AutoReplacementsHeader = "# --- 自动学习纠错（累计出现 2 次自动加入，行首加 # 可屏蔽） ---";

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private static readonly Lock FileGate = new();

    [GeneratedRegex(@"\s*:\s*([+-]?\d+(?:\.\d+)?)\s*$")]
    private static partial Regex TrailingScore();

    // Everyday English words that should not be promoted as standalone hotwords or replacement targets.
    private static readonly HashSet<string> CommonEnglishStopwords = new(StringComparer.OrdinalIgnoreCase)
    {
        "a", "an", "and", "are", "as", "at", "be", "been", "but", "by", "can", "come", "could",
        "did", "do", "does", "done", "down", "for", "from", "get", "go", "good", "got", "had",
        "has", "have", "he", "hello", "her", "here", "hi", "him", "his", "how", "i", "if", "in",
        "into", "is", "it", "its", "just", "know", "like", "make", "me", "more", "my", "new",
        "no", "not", "now", "of", "off", "ok", "okay", "old", "on", "one", "only", "or", "our",
        "out", "over", "please", "put", "right", "run", "said", "say", "see", "set", "she",
        "should", "so", "some", "take", "test", "than", "thank", "thanks", "that", "the", "their",
        "them", "then", "there", "these", "they", "this", "time", "to", "too", "try", "two",
        "up", "us", "use", "very", "want", "was", "way", "we", "well", "were", "what", "when",
        "where", "which", "who", "why", "will", "with", "work", "would", "yes", "you", "your"
    };

    // High-frequency short Chinese words that must not become automatic replacement left-hand sides.
    private static readonly HashSet<string> CommonCjkStopwords = new(StringComparer.Ordinal)
    {
        "我们", "你们", "他们", "这个", "那个", "什么", "怎么", "为什么", "可以", "不是",
        "没有", "已经", "现在", "一下", "一个", "这样", "那样", "如果", "但是", "因为",
        "所以", "或者", "还是", "需要", "应该", "觉得", "看到", "知道", "问题", "时候"
    };

    public readonly record struct LearnResult(List<string> AddedHotwords, List<string> AddedReplacements, int CandidateUpdates);

    // Common Chinese function/particle characters used as natural word boundaries when expanding a 1-char CJK mismatch.
    private const string CjkBoundaryParticles = "的了是在我你他她它把被给和与或这那个们吗呢吧啊呀哦嗯就都也还要会能想说看用让对从到为以于着过得地换开做写改加删查帮请";

    private readonly record struct DiffToken(string Text, bool IsCjk);
    private readonly record struct DiffHunk(int LocalStart, int LocalCount, int CloudStart, int CloudCount);

    /// <summary>
    /// Compares <paramref name="localText"/> and <paramref name="cloudText"/> and updates the hotwords
    /// and candidate files when high-confidence corrections are found.
    /// </summary>
    public static LearnResult Learn(string localText, string cloudText, string? hotwordsPath = null, string? candidatesPath = null)
    {
        var addedHotwords = new List<string>();
        var addedReplacements = new List<string>();
        var candidateUpdates = 0;

        if (string.IsNullOrWhiteSpace(localText) || string.IsNullOrWhiteSpace(cloudText))
            return new(addedHotwords, addedReplacements, 0);

        var localTokens = Tokenize(localText);
        var cloudTokens = Tokenize(cloudText);
        if (localTokens.Count < 2 || cloudTokens.Count < 2 || localTokens.Count > 200 || cloudTokens.Count > 200)
            return new(addedHotwords, addedReplacements, 0);

        var matches = ComputeLcsMatches(localTokens, cloudTokens);
        var overlap = (double)matches.Count / Math.Max(localTokens.Count, cloudTokens.Count);
        if (overlap < 0.40 || matches.Count == localTokens.Count && matches.Count == cloudTokens.Count)
            return new(addedHotwords, addedReplacements, 0);

        var hunks = ExtractHunks(localTokens, cloudTokens, matches);
        if (hunks.Count == 0) return new(addedHotwords, addedReplacements, 0);

        var hotwordCandidates = new List<string>();
        var replacementCandidates = new List<(string Wrong, string Right)>();

        foreach (var hunk in hunks)
        {
            if (hunk.LocalCount > 5 || hunk.CloudCount > 5) continue;
            var localSpan = localTokens.GetRange(hunk.LocalStart, hunk.LocalCount);
            var cloudSpan = cloudTokens.GetRange(hunk.CloudStart, hunk.CloudCount);

            // Tier 1: Extract technical/English terms present in cloudSpan (missing from localSpan).
            foreach (var term in ExtractHotwordTerms(localSpan, cloudSpan))
                hotwordCandidates.Add(term);

            // Tier 2: Extract clean misrecognition pairs for 2-hit promotion.
            if (TryExtractReplacementPair(localTokens, cloudTokens, hunk, localSpan, cloudSpan, out var pair))
                replacementCandidates.Add(pair);
        }

        if (hotwordCandidates.Count == 0 && replacementCandidates.Count == 0)
            return new(addedHotwords, addedReplacements, 0);

        var targetHotwords = hotwordsPath ?? SpeechHotwords.EnsureDefaultFile();
        var targetCandidates = candidatesPath ?? AppPaths.SpeechHotwordCandidatesFile;

        lock (FileGate)
        {
            var fileText = File.Exists(targetHotwords) ? File.ReadAllText(targetHotwords, Encoding.UTF8) : "";
            var (knownHotwords, knownRuleLefts, autoHotwordCount, autoRuleCount) = ScanExistingAndBlocked(fileText);

            var newHotwordLines = new List<string>();
            foreach (var term in hotwordCandidates)
            {
                if (autoHotwordCount + newHotwordLines.Count >= MaxAutoHotwords) break;
                if (!knownHotwords.Add(term)) continue;
                newHotwordLines.Add($"{term} :{AutoHotwordScore.ToString("0.##", CultureInfo.InvariantCulture)}");
                addedHotwords.Add(term);
            }

            var newRuleLines = new List<string>();
            if (replacementCandidates.Count > 0)
            {
                var counts = LoadCandidates(targetCandidates);
                var countsChanged = false;

                foreach (var (wrong, right) in replacementCandidates)
                {
                    if (knownRuleLefts.Contains(wrong)) continue;
                    var key = $"{wrong.ToLowerInvariant()}=>{right}";
                    var next = counts.GetValueOrDefault(key) + 1;
                    countsChanged = true;
                    candidateUpdates++;

                    if (next >= PromotionThreshold && autoRuleCount + newRuleLines.Count < MaxAutoReplacements)
                    {
                        counts.Remove(key);
                        knownRuleLefts.Add(wrong);
                        newRuleLines.Add($"{wrong} => {right}");
                        addedReplacements.Add($"{wrong} => {right}");
                    }
                    else
                    {
                        counts[key] = next;
                    }
                }

                if (countsChanged) SaveCandidates(targetCandidates, counts);
            }

            if (newHotwordLines.Count > 0 || newRuleLines.Count > 0)
            {
                var updated = AppendAutoLines(fileText, newHotwordLines, newRuleLines);
                var dir = Path.GetDirectoryName(targetHotwords);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                File.WriteAllText(targetHotwords, updated, Utf8NoBom);
                Log.Info($"Learned local STT terms: hotwords=[{string.Join(", ", addedHotwords)}] rules=[{string.Join(", ", addedReplacements)}]");
            }
        }

        return new(addedHotwords, addedReplacements, candidateUpdates);
    }

    private static List<DiffToken> Tokenize(string text)
    {
        var tokens = new List<DiffToken>();
        var i = 0;
        while (i < text.Length)
        {
            var ch = text[i];
            if (IsCjk(ch))
            {
                tokens.Add(new(ch.ToString(), true));
                i++;
                continue;
            }
            if (IsLatinOrDigit(ch))
            {
                var start = i;
                while (i < text.Length && (IsLatinOrDigit(text[i]) || (text[i] is '-' or '\'' && i + 1 < text.Length && IsLatinOrDigit(text[i + 1]))))
                    i++;
                tokens.Add(new(text[start..i], false));
                continue;
            }
            i++;
        }
        return tokens;
    }

    private static List<(int LocalIndex, int CloudIndex)> ComputeLcsMatches(List<DiffToken> a, List<DiffToken> b)
    {
        var n = a.Count;
        var m = b.Count;
        var dp = new int[n + 1, m + 1];
        for (var i = n - 1; i >= 0; i--)
        {
            for (var j = m - 1; j >= 0; j--)
            {
                if (string.Equals(a[i].Text, b[j].Text, StringComparison.OrdinalIgnoreCase))
                    dp[i, j] = dp[i + 1, j + 1] + 1;
                else
                    dp[i, j] = Math.Max(dp[i + 1, j], dp[i, j + 1]);
            }
        }

        var matches = new List<(int, int)>();
        int x = 0, y = 0;
        while (x < n && y < m)
        {
            if (string.Equals(a[x].Text, b[y].Text, StringComparison.OrdinalIgnoreCase))
            {
                matches.Add((x, y));
                x++;
                y++;
            }
            else if (dp[x + 1, y] >= dp[x, y + 1])
            {
                x++;
            }
            else
            {
                y++;
            }
        }
        return matches;
    }

    private static List<DiffHunk> ExtractHunks(
        List<DiffToken> local, List<DiffToken> cloud, List<(int LocalIndex, int CloudIndex)> matches)
    {
        var hunks = new List<DiffHunk>();
        int li = 0, ci = 0;
        foreach (var (ml, mc) in matches)
        {
            if (li < ml || ci < mc)
                hunks.Add(new(li, ml - li, ci, mc - ci));
            li = ml + 1;
            ci = mc + 1;
        }
        if (li < local.Count || ci < cloud.Count)
            hunks.Add(new(li, local.Count - li, ci, cloud.Count - ci));
        return hunks;
    }

    private static IEnumerable<string> ExtractHotwordTerms(List<DiffToken> localSpan, List<DiffToken> cloudSpan)
    {
        var localWords = new HashSet<string>(localSpan.Where(t => !t.IsCjk).Select(t => t.Text), StringComparer.OrdinalIgnoreCase);

        // If cloudSpan is a clean 2-word English technical name (e.g. "Claude Code", "Seelen UI"), prefer it as a phrase.
        if (cloudSpan.Count == 2 && cloudSpan.All(t => !t.IsCjk && HasAsciiLetter(t.Text))
            && cloudSpan.Any(t => IsGoodAutoHotword(t.Text)))
        {
            var phrase = $"{cloudSpan[0].Text} {cloudSpan[1].Text}";
            if (!string.Equals(JoinTokens(localSpan), phrase, StringComparison.OrdinalIgnoreCase))
                yield return phrase;
        }

        foreach (var token in cloudSpan)
        {
            if (token.IsCjk) continue;
            if (!IsGoodAutoHotword(token.Text)) continue;
            if (localWords.Contains(token.Text)) continue;
            yield return token.Text;
        }
    }

    private static bool IsGoodAutoHotword(string word)
    {
        if (word.Length < 2 || word.Length > 32) return false;
        if (!HasAsciiLetter(word)) return false;
        if (CommonEnglishStopwords.Contains(word)) return false;
        // Skip pure 2-letter lowercase words like "go"/"do" that aren't acronyms (uppercase like UI/AI/GO is ok).
        if (word.Length == 2 && word.All(char.IsLower)) return false;
        return true;
    }

    private static bool TryExtractReplacementPair(
        List<DiffToken> localTokens, List<DiffToken> cloudTokens, DiffHunk hunk,
        List<DiffToken> localSpan, List<DiffToken> cloudSpan, out (string Wrong, string Right) pair)
    {
        pair = default;
        if (localSpan.Count == 0 || cloudSpan.Count == 0) return false;

        // Case 1: Cloud target is an English / technical term (1-2 Latin tokens).
        if (cloudSpan.Count is >= 1 and <= 2 && cloudSpan.All(t => !t.IsCjk && HasAsciiLetter(t.Text)))
        {
            var right = JoinTokens(cloudSpan);
            if (right.Length < 2 || right.Length > 32 || CommonEnglishStopwords.Contains(right)) return false;

            // Local side must be compact: 1-3 Latin tokens, OR Latin + 1 CJK number (like "MP 三" => "MP3").
            var localLatin = localSpan.All(t => !t.IsCjk);
            var localLatinPlusCjkDigit = localSpan.Count == 2 && !localSpan[0].IsCjk && localSpan[1].IsCjk && "零一二三四五六七八九十".Contains(localSpan[1].Text[0]);
            if (!localLatin && !localLatinPlusCjkDigit) return false;
            if (localSpan.Count > 3) return false;

            var wrong = JoinTokens(localSpan);
            if (wrong.Length < 2 || string.Equals(wrong, right, StringComparison.OrdinalIgnoreCase)) return false;
            if (CommonEnglishStopwords.Contains(wrong)) return false;

            pair = (wrong, right);
            return true;
        }

        // Case 2: Equal-length Chinese homophone (1-4 CJK chars; a 1-char mismatch expands to surrounding CJK word context).
        if (localSpan.Count == cloudSpan.Count && localSpan.Count is >= 1 and <= 4
            && localSpan.All(t => t.IsCjk) && cloudSpan.All(t => t.IsCjk))
        {
            var lStart = hunk.LocalStart;
            var lEnd = hunk.LocalStart + hunk.LocalCount;
            var cStart = hunk.CloudStart;
            var cEnd = hunk.CloudStart + hunk.CloudCount;

            if (lEnd - lStart == 1)
            {
                // Expand by at most 1 adjacent identical non-particle CJK char on each side (2-3 chars total),
                // so the same misheard word produces the same key across different surrounding sentences.
                if (lStart > 0 && cStart > 0 && CanExpandCjk(localTokens[lStart - 1], cloudTokens[cStart - 1]))
                {
                    lStart--;
                    cStart--;
                }
                if (lEnd < localTokens.Count && cEnd < cloudTokens.Count && CanExpandCjk(localTokens[lEnd], cloudTokens[cEnd]))
                {
                    lEnd++;
                    cEnd++;
                }
            }

            var len = lEnd - lStart;
            if (len < 2 || len > 4) return false;
            var wrongTokens = localTokens.GetRange(lStart, len);
            var rightTokens = cloudTokens.GetRange(cStart, len);
            var diffs = 0;
            for (var i = 0; i < len; i++)
                if (wrongTokens[i].Text != rightTokens[i].Text) diffs++;
            if (diffs == 0 || diffs > 2) return false;

            var wrong = JoinTokens(wrongTokens);
            var right = JoinTokens(rightTokens);
            if (CommonCjkStopwords.Contains(wrong) || CommonCjkStopwords.Contains(right)) return false;

            pair = (wrong, right);
            return true;
        }

        return false;
    }

    private static bool CanExpandCjk(DiffToken a, DiffToken b) =>
        a.IsCjk && b.IsCjk && a.Text == b.Text && !CjkBoundaryParticles.Contains(a.Text[0]);

    private static string JoinTokens(List<DiffToken> tokens)
    {
        if (tokens.Count == 0) return "";
        if (tokens.Count == 1) return tokens[0].Text;
        var sb = new StringBuilder();
        for (var i = 0; i < tokens.Count; i++)
        {
            if (i > 0 && (!tokens[i - 1].IsCjk || !tokens[i].IsCjk))
                sb.Append(' ');
            sb.Append(tokens[i].Text);
        }
        return sb.ToString();
    }

    private static (HashSet<string> Hotwords, HashSet<string> RuleLefts, int AutoHotwords, int AutoRules) ScanExistingAndBlocked(string text)
    {
        var hotwords = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var ruleLefts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var autoHotwords = 0;
        var autoRules = 0;
        var section = 0; // 0 = manual, 1 = auto hotwords, 2 = auto rules

        foreach (var raw in text.Split('\n'))
        {
            var trimmed = raw.Trim().TrimStart('\uFEFF');
            if (trimmed.Length == 0) continue;
            if (trimmed == AutoHotwordsHeader) { section = 1; continue; }
            if (trimmed == AutoReplacementsHeader) { section = 2; continue; }

            var isComment = trimmed.StartsWith('#');
            var body = isComment ? trimmed.TrimStart('#').Trim() : trimmed;
            if (body.Length == 0) continue;

            var arrow = body.IndexOf("=>", StringComparison.Ordinal);
            if (arrow > 0)
            {
                var left = body[..arrow].Trim();
                if (left.Length > 0)
                {
                    ruleLefts.Add(left);
                    if (!isComment && section == 2) autoRules++;
                }
                continue;
            }

            // Treat commented-out single entries (like "# FooBar :2.5" or "# FooBar") as blocked too.
            var match = TrailingScore().Match(body);
            var phrase = match.Success ? body[..match.Index].Trim() : body;
            if (phrase.Length > 0 && (!isComment || (!phrase.Contains('—') && !phrase.StartsWith("---") && phrase.Length <= 40)))
            {
                hotwords.Add(phrase);
                if (!isComment && section == 1) autoHotwords++;
            }
        }
        return (hotwords, ruleLefts, autoHotwords, autoRules);
    }

    private static string AppendAutoLines(string existingText, List<string> newHotwords, List<string> newRules)
    {
        var lines = existingText.Replace("\r\n", "\n").Split('\n').ToList();
        while (lines.Count > 0 && string.IsNullOrWhiteSpace(lines[^1])) lines.RemoveAt(lines.Count - 1);

        if (newHotwords.Count > 0)
            InsertIntoSection(lines, AutoHotwordsHeader, newHotwords);
        if (newRules.Count > 0)
            InsertIntoSection(lines, AutoReplacementsHeader, newRules);

        return string.Join(Environment.NewLine, lines) + Environment.NewLine;
    }

    private static void InsertIntoSection(List<string> lines, string header, List<string> items)
    {
        var headerIdx = lines.FindIndex(l => l.Trim() == header);
        if (headerIdx < 0)
        {
            if (lines.Count > 0) lines.Add("");
            lines.Add(header);
            lines.AddRange(items);
            return;
        }

        // Insert at the end of this section (right before the next "# ---" header or EOF).
        var insertAt = headerIdx + 1;
        while (insertAt < lines.Count && !lines[insertAt].Trim().StartsWith("# ---", StringComparison.Ordinal))
            insertAt++;
        while (insertAt > headerIdx + 1 && string.IsNullOrWhiteSpace(lines[insertAt - 1]))
            insertAt--;

        lines.InsertRange(insertAt, items);
    }

    private static Dictionary<string, int> LoadCandidates(string path)
    {
        try
        {
            if (!File.Exists(path)) return new(StringComparer.Ordinal);
            return JsonSerializer.Deserialize<Dictionary<string, int>>(File.ReadAllText(path, Encoding.UTF8))
                ?? new(StringComparer.Ordinal);
        }
        catch
        {
            return new(StringComparer.Ordinal);
        }
    }

    private static void SaveCandidates(string path, Dictionary<string, int> counts)
    {
        try
        {
            // Keep candidate cache bounded so it never grows unbounded over months.
            if (counts.Count > 300)
            {
                foreach (var key in counts.OrderBy(kv => kv.Value).Take(counts.Count - 200).Select(kv => kv.Key).ToList())
                    counts.Remove(key);
            }
            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.WriteAllText(path, JsonSerializer.Serialize(counts, new JsonSerializerOptions { WriteIndented = true }), Utf8NoBom);
        }
        catch (Exception error)
        {
            Log.Warning($"Could not save STT hotword candidates: {error.Message}");
        }
    }

    private static bool IsCjk(char ch) =>
        (ch >= '\u4E00' && ch <= '\u9FFF') || (ch >= '\u3400' && ch <= '\u4DBF');

    private static bool IsLatinOrDigit(char ch) =>
        (ch >= 'A' && ch <= 'Z') || (ch >= 'a' && ch <= 'z') || (ch >= '0' && ch <= '9');

    private static bool HasAsciiLetter(string s) =>
        s.Any(c => (c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z'));
}
