using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Skyreach.Core.Diagnostics;

namespace Skyreach.Core.Voice;

/// <summary>
/// Compiles a human-readable hotwords file (one phrase per line, optional :score, plus optional
/// "wrong => right" pronunciation/homophone correction rules) for local sherpa-onnx recognition.
/// </summary>
public static partial class SpeechHotwords
{
    public const float DefaultScore = 2.0f;
    public const int DefaultMaxActivePaths = 4;

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    [GeneratedRegex(@"\s*:\s*([+-]?\d+(?:\.\d+)?)\s*$")]
    private static partial Regex TrailingScore();

    private const string StarterContent = """
        # Skyreach 本地语音识别热词与纠错表（UTF-8）
        # 1) 热词加权：每行一个词或短语，可在末尾用 :分值 指定权重（默认 2.0，建议 1.5 ~ 3.5）
        #    例如：Claude :3.0
        # 2) 同音/口音纠错：用 => 指定把固定误识词直接纠正为目标词（自动忽略英文大小写并检查词边界）
        #    例如：cloud => Claude
        # 保存后下次语音识别会自动重新加载，无需重启 Skyreach。

        # --- 热词加权（Beam Search 优先匹配） ---
        Claude :3.0
        Claude Code :3.0
        ChatGPT :3.0
        Codex :3.0
        DeepSeek :3.0
        Antigravity :3.0
        Skyreach :3.0
        Gemini :2.5
        GitHub :2.5
        Python :2.0
        Docker :2.0
        Windows :1.8
        PowerShell :2.0
        TypeScript :2.0
        Avalonia :2.0
        Whisper :2.0
        Sherpa :2.0
        GPT-SoVITS :2.0
        Seelen UI :2.0
        MCP :2.0
        API :1.8
        OBS :2.0
        TTS :2.0
        AGY :2.0
        MP3 :2.0
        WebP :1.8
        GIF :1.8
        守岸人 :2.5
        鸣潮 :2.2
        旁路对话 :2.2
        集束搜索 :2.5
        桌宠 :2.0

        # --- 同音 / 英文口音自动纠正（可按需增删） ---
        cloud => Claude
        call desk => Codex
        code desk => Codex
        deepsick => DeepSeek
        deep sick => DeepSeek
        deep sea => DeepSeek
        deepseek => DeepSeek
        chat GPT => ChatGPT
        get hub => GitHub
        MP 三 => MP3
        集数搜索 => 集束搜索
        极数搜索 => 集束搜索
        """;

    /// <summary>Creates a starter hotwords file if none exists yet.</summary>
    public static string EnsureDefaultFile(string? path = null)
    {
        var target = path ?? AppPaths.SpeechHotwordsFile;
        try
        {
            if (!File.Exists(target))
            {
                var dir = Path.GetDirectoryName(target);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                File.WriteAllText(target, StarterContent + Environment.NewLine, Utf8NoBom);
            }
        }
        catch (Exception error)
        {
            Log.Warning($"Could not create default hotwords file at {target}: {error.Message}");
        }
        return target;
    }

    public readonly record struct HotwordEntry(string Phrase, float? Score);
    public readonly record struct ReplacementRule(string Pattern, string Replacement, Regex Matcher);

    public sealed record ParsedFile(List<HotwordEntry> Hotwords, List<ReplacementRule> Replacements);

    /// <summary>Parses both hotword entries and "wrong => right" correction rules.</summary>
    public static ParsedFile ParseFile(string text)
    {
        var hotwords = new List<HotwordEntry>();
        var rawRules = new List<(string Pattern, string Replacement)>();
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim().TrimStart('\uFEFF');
            if (line.Length == 0 || line.StartsWith('#')) continue;

            var arrow = line.IndexOf("=>", StringComparison.Ordinal);
            if (arrow > 0)
            {
                var left = line[..arrow].Trim();
                var right = line[(arrow + 2)..].Trim();
                if (left.Length > 0 && right.Length > 0)
                    rawRules.Add((left, right));
                continue;
            }

            float? score = null;
            var match = TrailingScore().Match(line);
            if (match.Success && float.TryParse(match.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed))
            {
                score = parsed;
                line = line[..match.Index].Trim();
            }
            if (line.Length > 0) hotwords.Add(new(line, score));
        }

        // Longest pattern first so multi-word rules win before single-word ones.
        var rules = rawRules
            .OrderByDescending(r => r.Pattern.Length)
            .Select(r => new ReplacementRule(r.Pattern, r.Replacement, BuildRuleRegex(r.Pattern)))
            .ToList();
        return new(hotwords, rules);
    }

    /// <summary>Parses only the hotword boosting entries from a hotwords text.</summary>
    public static List<HotwordEntry> Parse(string text) => ParseFile(text).Hotwords;

    /// <summary>Applies the "wrong => right" correction rules to a recognized transcript.</summary>
    public static string ApplyReplacements(string text, IReadOnlyList<ReplacementRule> rules)
    {
        if (string.IsNullOrEmpty(text) || rules.Count == 0) return text;
        var current = text;
        foreach (var rule in rules)
            current = rule.Matcher.Replace(current, rule.Replacement);
        return current;
    }

    private static Regex BuildRuleRegex(string pattern)
    {
        // Allow flexible spaces between words in the pattern (e.g. "chat GPT" matches "chat  GPT" or "chatGPT").
        var parts = pattern.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var body = string.Join(@"\s*", parts.Select(Regex.Escape));
        var startBoundary = IsLatinOrDigit(pattern[0]) ? @"(?<![A-Za-z0-9])" : "";
        var endBoundary = IsLatinOrDigit(pattern[^1]) ? @"(?![A-Za-z0-9])" : "";
        return new Regex(startBoundary + body + endBoundary, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    }

    /// <summary>Token vocabulary loaded from a model's tokens.txt.</summary>
    public sealed class TokenVocab
    {
        public HashSet<string> Exact { get; }
        public Dictionary<string, string> LowerToToken { get; }
        public bool HasSpPrefix { get; }
        public int MaxTokenLength { get; }

        private TokenVocab(HashSet<string> exact, Dictionary<string, string> lower, bool hasSpPrefix, int maxLen)
        {
            Exact = exact;
            LowerToToken = lower;
            HasSpPrefix = hasSpPrefix;
            MaxTokenLength = maxLen;
        }

        public static TokenVocab Load(string tokensPath)
        {
            var exact = new HashSet<string>(StringComparer.Ordinal);
            var lower = new Dictionary<string, string>(StringComparer.Ordinal);
            var hasSp = false;
            var maxLen = 1;
            foreach (var raw in File.ReadLines(tokensPath, Encoding.UTF8))
            {
                var line = raw.Trim();
                if (line.Length == 0) continue;
                var sep = line.LastIndexOf(' ');
                var token = sep > 0 ? line[..sep] : line;
                if (token.Length == 0 || token.StartsWith('<')) continue;
                exact.Add(token);
                if (token[0] == '▁') hasSp = true;
                if (token.Length > maxLen) maxLen = token.Length;
                var key = token.ToLowerInvariant();
                if (!lower.ContainsKey(key) || token == key) lower[key] = token;
            }
            return new(exact, lower, hasSp, maxLen);
        }
    }

    /// <summary>
    /// Segments a phrase into space-separated tokens that exist verbatim in <paramref name="vocab"/>.
    /// Returns null if any required part cannot be represented by the vocabulary.
    /// </summary>
    public static List<string>? TokenizePhrase(string phrase, TokenVocab vocab)
    {
        var output = new List<string>();
        var i = 0;
        while (i < phrase.Length)
        {
            var ch = phrase[i];
            if (char.IsWhiteSpace(ch) || ch is '-' or '_' or '/' or '·')
            {
                i++;
                continue;
            }
            if (IsCjk(ch))
            {
                var prefixed = "▁" + ch;
                if (vocab.HasSpPrefix && vocab.Exact.Contains(prefixed))
                    output.Add(prefixed);
                else if (vocab.Exact.Contains(ch.ToString()))
                    output.Add(ch.ToString());
                else
                    return null;
                i++;
                continue;
            }
            if (IsLatinOrDigit(ch))
            {
                var start = i;
                while (i < phrase.Length && (IsLatinOrDigit(phrase[i]) || phrase[i] == '\'')) i++;
                var word = phrase[start..i];
                var pieces = SegmentWord(word, vocab);
                if (pieces == null) return null;
                output.AddRange(pieces);
                continue;
            }
            var single = ch.ToString();
            if (vocab.Exact.Contains(single)) output.Add(single);
            else if (vocab.HasSpPrefix && vocab.Exact.Contains("▁" + ch)) output.Add("▁" + ch);
            i++;
        }
        return output.Count > 0 ? output : null;
    }

    /// <summary>
    /// Compiles <paramref name="hotwordsPath"/> for the given model's <paramref name="tokensPath"/>,
    /// writing the compiled file into <paramref name="compiledPath"/>. Returns the compiled path, entry count,
    /// and post-recognition replacement rules.
    /// </summary>
    public static (string? Path, int Count, List<ReplacementRule> Replacements) Compile(string hotwordsPath, string tokensPath, string compiledPath)
    {
        if (!File.Exists(hotwordsPath) || !File.Exists(tokensPath)) return (null, 0, []);
        var parsed = ParseFile(File.ReadAllText(hotwordsPath, Encoding.UTF8));
        if (parsed.Hotwords.Count == 0) return (null, 0, parsed.Replacements);

        var vocab = TokenVocab.Load(tokensPath);
        var lines = new List<string>(parsed.Hotwords.Count);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in parsed.Hotwords)
        {
            var tokens = TokenizePhrase(entry.Phrase, vocab);
            if (tokens == null) continue;
            var joined = string.Join(' ', tokens);
            if (!seen.Add(joined)) continue;
            var line = entry.Score is { } score
                ? $"{joined} :{score.ToString("0.##", CultureInfo.InvariantCulture)}"
                : joined;
            lines.Add(line);
        }
        if (lines.Count == 0) return (null, 0, parsed.Replacements);

        var dir = Path.GetDirectoryName(compiledPath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        File.WriteAllText(compiledPath, string.Join('\n', lines) + "\n", Utf8NoBom);
        return (compiledPath, lines.Count, parsed.Replacements);
    }

    private static List<string>? SegmentWord(string word, TokenVocab vocab)
    {
        var text = vocab.HasSpPrefix ? "▁" + word : word;
        var n = text.Length;
        var cost = new double[n + 1];
        var prev = new int[n + 1];
        var chosen = new string?[n + 1];
        Array.Fill(cost, double.PositiveInfinity);
        cost[0] = 0;

        for (var i = 0; i < n; i++)
        {
            if (double.IsPositiveInfinity(cost[i])) continue;
            var maxEnd = Math.Min(n, i + vocab.MaxTokenLength);
            for (var j = i + 1; j <= maxEnd; j++)
            {
                var sub = text[i..j];
                string? token = null;
                double stepCost;
                if (vocab.Exact.Contains(sub))
                {
                    token = sub;
                    stepCost = 1.0 - (j - i) * 0.001;
                }
                else if (vocab.LowerToToken.TryGetValue(sub.ToLowerInvariant(), out var mapped))
                {
                    token = mapped;
                    stepCost = 1.15 - (j - i) * 0.001;
                }
                else
                {
                    continue;
                }

                var candidate = cost[i] + stepCost;
                if (candidate < cost[j])
                {
                    cost[j] = candidate;
                    prev[j] = i;
                    chosen[j] = token;
                }
            }
        }

        if (double.IsPositiveInfinity(cost[n])) return null;
        var pieces = new List<string>();
        for (var pos = n; pos > 0; pos = prev[pos])
            pieces.Add(chosen[pos]!);
        pieces.Reverse();
        return pieces;
    }

    private static bool IsCjk(char ch) =>
        (ch >= '\u4E00' && ch <= '\u9FFF') || (ch >= '\u3400' && ch <= '\u4DBF');

    private static bool IsLatinOrDigit(char ch) =>
        (ch >= 'A' && ch <= 'Z') || (ch >= 'a' && ch <= 'z') || (ch >= '0' && ch <= '9');
}
