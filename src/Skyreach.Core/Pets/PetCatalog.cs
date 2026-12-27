using System.Text.Json;

namespace Skyreach.Core.Pets;

/// <summary>Optional visual dialog theme provided by a pet's pet.json.</summary>
public sealed record PetTheme(
    bool? IsLight = null,
    string? PanelTop = null,
    string? PanelBottom = null,
    string? PanelBorderTop = null,
    string? PanelBorderBottom = null,
    double? PanelBorderThickness = null,
    double? PanelCornerRadius = null,
    string? PanelShadow = null,
    string? FontFamily = null,
    double? FontSize = null,
    double? SubtitleFontSize = null,
    string? TextColor = null,
    string? MutedTextColor = null,
    string? FaintTextColor = null,
    string? Accent = null,
    string? AccentDeep = null,
    string? AccentForeground = null,
    string? Surface = null,
    string? SurfaceHover = null,
    string? UserBubble = null,
    string? UserBubbleBorder = null,
    string? UserBubbleText = null,
    string? UserBubbleRadius = null,
    string? ReplyBubble = null,
    string? ReplyBubbleBorder = null,
    string? ReplyBubbleRadius = null,
    string? ReplyBubblePadding = null,
    string? ComposerBackground = null,
    string? ComposerBorder = null,
    string? CodeBackground = null,
    string? InlineCodeBackground = null,
    string? RuleColor = null,
    string? QuoteColor = null);

/// <summary>Optional custom animation override (animated GIF/WebP/PNG file or extended spritesheet row).</summary>
public sealed record PetCustomAnimation(
    string? File = null,
    int? Row = null,
    int[]? Durations = null,
    bool Loop = true,
    double Scale = 1.0);

/// <summary>A Codex-format pet: pet.json plus a 1536-px-wide sprite sheet (and/or custom GIF/WebP animations).</summary>
public sealed record PetInfo(
    string Directory,
    string DisplayName,
    string SpritesheetPath,
    int SpriteVersion,
    PetTheme? Theme = null,
    IReadOnlyDictionary<string, PetCustomAnimation>? Animations = null,
    IReadOnlyDictionary<string, string[]>? Interactions = null)
{
    public const int FrameWidth = 192;
    public const int FrameHeight = 208;
    public int Rows => SpriteVersion == 2 ? 11 : 9;
}

/// <summary>Animation rows and per-frame durations, in milliseconds.</summary>
public static class PetAnimations
{
    public static readonly IReadOnlyDictionary<string, (int Row, int[] Durations)> All = new Dictionary<string, (int, int[])>
    {
        ["idle"] = (0, [280, 110, 110, 140, 140, 320]),
        ["running-right"] = (1, [120, 120, 120, 120, 120, 120, 120, 220]),
        ["running-left"] = (2, [120, 120, 120, 120, 120, 120, 120, 220]),
        ["waving"] = (3, [140, 140, 140, 280]),
        ["jumping"] = (4, [140, 140, 140, 140, 280]),
        ["failed"] = (5, [140, 140, 140, 140, 140, 140, 140, 240]),
        ["waiting"] = (6, [150, 150, 150, 150, 150, 260]),
        ["running"] = (7, [120, 120, 120, 120, 120, 220]),
        ["review"] = (8, [150, 150, 150, 150, 150, 280]),
    };
}

public static class PetCatalog
{
    public const string DefaultPetFolder = "shorekeeper-solaris";

    public static string DefaultPetDirectory => Path.Combine(AppPaths.BundledPetsDirectory, DefaultPetFolder);

    public static IReadOnlyList<PetInfo> Available() =>
        AvailableFromRoots(AppPaths.BundledPetsDirectory, AppPaths.DownloadedPetsDirectory);

    public static IReadOnlyList<PetInfo> AvailableFromRoots(params string[] roots)
    {
        var pets = new List<PetInfo>();
        var indexByFolder = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var root in roots)
        {
            if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root)) continue;
            foreach (var folder in Directory.GetDirectories(root).Order())
            {
                var pet = Load(folder);
                if (pet is null) continue;
                var key = Path.GetFileName(folder);
                if (indexByFolder.TryGetValue(key, out var existing))
                    pets[existing] = pet;
                else
                {
                    indexByFolder[key] = pets.Count;
                    pets.Add(pet);
                }
            }
        }
        return pets;
    }

    public static PetInfo? Load(string path)
    {
        var manifest = Directory.Exists(path) ? Path.Combine(path, "pet.json") : path;
        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(manifest).TrimStart('﻿'));
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;
            var folder = Path.GetDirectoryName(Path.GetFullPath(manifest))!;
            var name = root.TryGetProperty("displayName", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString()! : Path.GetFileName(folder);
            var sheet = root.TryGetProperty("spritesheetPath", out var s) && s.ValueKind == JsonValueKind.String ? s.GetString()! : "spritesheet.webp";
            var version = root.TryGetProperty("spriteVersionNumber", out var v) && v.ValueKind == JsonValueKind.Number ? v.GetInt32() : 1;
            if (version is not (1 or 2)) return null;
            var sheetPath = Path.Combine(folder, sheet);
            PetTheme? theme = null;
            if (root.TryGetProperty("theme", out var t) && t.ValueKind == JsonValueKind.Object)
            {
                static string? Str(JsonElement e, string key) =>
                    e.TryGetProperty(key, out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;
                static double? Num(JsonElement e, string key) =>
                    e.TryGetProperty(key, out var p) && p.ValueKind == JsonValueKind.Number ? p.GetDouble() : null;
                static bool? Flag(JsonElement e, string key) =>
                    e.TryGetProperty(key, out var p) && (p.ValueKind == JsonValueKind.True || p.ValueKind == JsonValueKind.False) ? p.GetBoolean() : null;
                theme = new PetTheme(
                    IsLight: Flag(t, "isLight"),
                    PanelTop: Str(t, "panelTop"),
                    PanelBottom: Str(t, "panelBottom"),
                    PanelBorderTop: Str(t, "panelBorderTop"),
                    PanelBorderBottom: Str(t, "panelBorderBottom"),
                    PanelBorderThickness: Num(t, "panelBorderThickness"),
                    PanelCornerRadius: Num(t, "panelCornerRadius"),
                    PanelShadow: Str(t, "panelShadow"),
                    FontFamily: Str(t, "fontFamily"),
                    FontSize: Num(t, "fontSize"),
                    SubtitleFontSize: Num(t, "subtitleFontSize"),
                    TextColor: Str(t, "textColor"),
                    MutedTextColor: Str(t, "mutedTextColor"),
                    FaintTextColor: Str(t, "faintTextColor"),
                    Accent: Str(t, "accent"),
                    AccentDeep: Str(t, "accentDeep"),
                    AccentForeground: Str(t, "accentForeground"),
                    Surface: Str(t, "surface"),
                    SurfaceHover: Str(t, "surfaceHover"),
                    UserBubble: Str(t, "userBubble"),
                    UserBubbleBorder: Str(t, "userBubbleBorder"),
                    UserBubbleText: Str(t, "userBubbleText"),
                    UserBubbleRadius: Str(t, "userBubbleRadius"),
                    ReplyBubble: Str(t, "replyBubble"),
                    ReplyBubbleBorder: Str(t, "replyBubbleBorder"),
                    ReplyBubbleRadius: Str(t, "replyBubbleRadius"),
                    ReplyBubblePadding: Str(t, "replyBubblePadding"),
                    ComposerBackground: Str(t, "composerBackground"),
                    ComposerBorder: Str(t, "composerBorder"),
                    CodeBackground: Str(t, "codeBackground"),
                    InlineCodeBackground: Str(t, "inlineCodeBackground"),
                    RuleColor: Str(t, "ruleColor"),
                    QuoteColor: Str(t, "quoteColor"));
            }
            Dictionary<string, PetCustomAnimation>? animations = null;
            void AddAnim(string key, PetCustomAnimation anim)
            {
                if (string.IsNullOrWhiteSpace(key)) return;
                animations ??= new Dictionary<string, PetCustomAnimation>(StringComparer.OrdinalIgnoreCase);
                animations[key.Trim().ToLowerInvariant()] = anim;
            }
            // Auto-discover drop-in animated GIF / WebP / PNG files placed in <pet>/actions/<name>.<ext>
            var actionsDir = Path.Combine(folder, "actions");
            if (Directory.Exists(actionsDir))
            {
                foreach (var file in Directory.GetFiles(actionsDir).Order())
                {
                    var ext = Path.GetExtension(file).ToLowerInvariant();
                    if (ext is not (".gif" or ".webp" or ".png" or ".apng")) continue;
                    var key = Path.GetFileNameWithoutExtension(file);
                    AddAnim(key, new PetCustomAnimation(File: file));
                }
            }
            if (root.TryGetProperty("animations", out var animsEl) && animsEl.ValueKind == JsonValueKind.Object)
            {
                foreach (var prop in animsEl.EnumerateObject())
                {
                    if (prop.Value.ValueKind == JsonValueKind.String)
                    {
                        var rel = prop.Value.GetString();
                        if (!string.IsNullOrWhiteSpace(rel))
                        {
                            var resolved = Path.IsPathRooted(rel) ? rel : Path.Combine(folder, rel);
                            AddAnim(prop.Name, new PetCustomAnimation(File: resolved));
                        }
                    }
                    else if (prop.Value.ValueKind == JsonValueKind.Object)
                    {
                        var obj = prop.Value;
                        string? file = null;
                        if (obj.TryGetProperty("file", out var fEl) && fEl.ValueKind == JsonValueKind.String && fEl.GetString() is { Length: > 0 } rel)
                            file = Path.IsPathRooted(rel) ? rel : Path.Combine(folder, rel);
                        int? row = obj.TryGetProperty("row", out var rEl) && rEl.ValueKind == JsonValueKind.Number ? rEl.GetInt32() : null;
                        int[]? durations = null;
                        if (obj.TryGetProperty("durations", out var dEl) && dEl.ValueKind == JsonValueKind.Array)
                        {
                            var list = new List<int>();
                            foreach (var item in dEl.EnumerateArray())
                                if (item.ValueKind == JsonValueKind.Number && item.GetInt32() is > 0 and var ms) list.Add(ms);
                            if (list.Count > 0) durations = [.. list];
                        }
                        var loop = !obj.TryGetProperty("loop", out var lEl) || lEl.ValueKind != JsonValueKind.False;
                        var scale = obj.TryGetProperty("scale", out var scEl) && scEl.ValueKind == JsonValueKind.Number ? Math.Clamp(scEl.GetDouble(), 0.3, 2.5) : 1.0;
                        if (file != null || row != null)
                            AddAnim(prop.Name, new PetCustomAnimation(file, row, durations, loop, scale));
                    }
                }
            }

            Dictionary<string, string[]>? interactions = null;
            if (root.TryGetProperty("interactions", out var interEl) && interEl.ValueKind == JsonValueKind.Object)
            {
                foreach (var prop in interEl.EnumerateObject())
                {
                    if (prop.Value.ValueKind == JsonValueKind.Array)
                    {
                        var lines = prop.Value.EnumerateArray()
                            .Where(x => x.ValueKind == JsonValueKind.String)
                            .Select(x => x.GetString() ?? "")
                            .Where(x => x.Length > 0)
                            .ToArray();
                        if (lines.Length > 0)
                        {
                            interactions ??= new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase);
                            interactions[prop.Name.Trim().ToLowerInvariant()] = lines;
                        }
                    }
                }
            }

            var hasSheet = File.Exists(sheetPath);
            var hasGifIdle = animations != null && animations.TryGetValue("idle", out var idleAnim) && idleAnim.File != null && File.Exists(idleAnim.File);
            return hasSheet || hasGifIdle
                ? new PetInfo(folder, name, hasSheet ? sheetPath : "", version, theme, animations, interactions)
                : null;
        }
        catch (Exception error) when (error is IOException or JsonException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }
}
