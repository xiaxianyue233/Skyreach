using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using SkiaSharp;
using Skyreach.Core.Diagnostics;
using Skyreach.Core.Pets;

namespace Skyreach.App.Controls;

public enum PetEffect
{
    None,
    Bounce,
    PetHearts,
    Sparkles,
}

/// <summary>
/// Plays a Codex-format pet plus optional extended spritesheet rows, animated GIF/WebP clips,
/// temporary interactive reactions, elastic micro-effects, and smooth edge-dock peeking.
/// </summary>
public sealed class PetSprite : Control
{
    public static readonly StyledProperty<string?> PetPathProperty = AvaloniaProperty.Register<PetSprite, string?>(nameof(PetPath));
    public static readonly StyledProperty<string> StateProperty = AvaloniaProperty.Register<PetSprite, string>(nameof(State), "idle");
    public static readonly StyledProperty<string> IdleModeProperty = AvaloniaProperty.Register<PetSprite, string>(nameof(IdleMode), "always");
    public static readonly StyledProperty<int> IdleSecondsProperty = AvaloniaProperty.Register<PetSprite, int>(nameof(IdleSeconds), 10);

    private sealed class AnimatedClip : IDisposable
    {
        public required IReadOnlyList<Bitmap> Frames { get; init; }
        public required int[] Durations { get; init; }
        public bool Loop { get; init; } = true;
        public double Scale { get; init; } = 1.0;

        public void Dispose()
        {
            foreach (var f in Frames) f.Dispose();
        }
    }

    private sealed record ResolvedAnimation(
        string Key,
        int? Row,
        AnimatedClip? Clip,
        int[] Durations,
        bool Loop,
        double Scale);

    private sealed class Particle
    {
        public double X, Y, Vx, Vy, Size, Age, Life;
        public bool IsHeart;
        public Color Color;
    }

    private static readonly IReadOnlyDictionary<string, string[]> FallbackChains = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase)
    {
        ["hover"] = ["hover", "waving", "idle"],
        ["edge_peek"] = ["edge_peek", "hover", "waving", "idle"],
        ["pet"] = ["pet", "review", "waving", "idle"],
        ["doubleclick"] = ["doubleclick", "jumping", "waving", "idle"],
        ["drop"] = ["drop", "jumping", "idle"],
        ["done"] = ["done", "jumping", "waving", "idle"],
        ["feed"] = ["feed", "jumping", "review", "idle"],
        ["sleep"] = ["sleep", "idle"],
        ["reading"] = ["reading", "running", "idle"],
        ["writing"] = ["writing", "running", "idle"],
        ["working"] = ["working", "running", "idle"],
        ["drag"] = ["drag", "running-right", "idle"],
    };

    private readonly DispatcherTimer _timer;
    private readonly Dictionary<string, AnimatedClip> _clips = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<Particle> _particles = [];
    private readonly Random _rng = new();

    private PetInfo? _pet;
    private Bitmap? _sheet;
    private ResolvedAnimation? _current;
    private string _animation = "idle";
    private int _frame;
    private double _elapsed;
    private DateTime _lastTick = DateTime.UtcNow;
    private DateTime _idleStarted = DateTime.UtcNow;
    private (int X, int Y) _lastPointer;
    private DateTime _lastPointerMove = DateTime.MinValue;
    private int? _look;

    // Temporary interactive reaction (hover greeting, petting, double-click, drop bounce, feed, celebration)
    private string? _reaction;
    private DateTime _reactionUntil;
    private PetEffect _effect;
    private double _effectAge;
    private double _effectDuration;

    // Smooth edge-docking slide (-1 = tucked left, 0 = normal, +1 = tucked right)
    private int _edgeDockSide;
    private bool _edgeTucked;
    private double _edgeSlide; // 0 = fully visible, 1 = tucked ~48% into screen edge

    public PetSprite()
    {
        _timer = new DispatcherTimer(TimeSpan.FromMilliseconds(33), DispatcherPriority.Render, (_, _) => Tick());
    }

    public string? PetPath { get => GetValue(PetPathProperty); set => SetValue(PetPathProperty, value); }
    public string State { get => GetValue(StateProperty); set => SetValue(StateProperty, value); }
    public string IdleMode { get => GetValue(IdleModeProperty); set => SetValue(IdleModeProperty, value); }
    public int IdleSeconds { get => GetValue(IdleSecondsProperty); set => SetValue(IdleSecondsProperty, value); }

    /// <summary>Currently loaded pet metadata (including custom themes, animations, and lines).</summary>
    public PetInfo? CurrentPet => _pet;

    /// <summary>Global mouse position in screen pixels; null when unknown.</summary>
    public Func<(int X, int Y)?>? CursorPosition { get; set; }

    /// <summary>Overrides <see cref="State"/> while the pet is being dragged.</summary>
    public string? DragAnimation
    {
        get;
        set
        {
            field = value;
            if (value != null) _reaction = null;
            SyncAnimation();
        }
    }

    /// <summary>Reloads the current pet from disk (used after importing new GIF actions).</summary>
    public void Reload() => Load();

    /// <summary>Sets whether the pet is currently tucked into the left (-1), right (+1), or neither (0) screen edge.</summary>
    public void SetEdgeDock(int side, bool tucked)
    {
        _edgeDockSide = Math.Clamp(side, -1, 1);
        _edgeTucked = side != 0 && tucked;
    }

    /// <summary>True while visually tucked partially off-screen at an edge.</summary>
    public bool IsEdgeTucked => _edgeTucked && _edgeDockSide != 0;

    /// <summary>Plays a temporary reaction animation with optional elastic physics / particle flourish.</summary>
    public void PlayReaction(string animation, TimeSpan duration, PetEffect effect = PetEffect.None)
    {
        if (DragAnimation != null) return;
        // Do not override active error or listening states with casual reactions.
        if (State is "failed" or "waiting") return;
        _reaction = animation;
        _reactionUntil = DateTime.UtcNow + duration;
        if (effect != PetEffect.None)
        {
            _effect = effect;
            _effectAge = 0;
            _effectDuration = effect == PetEffect.Bounce ? 0.65 : 1.45;
            SpawnParticles(effect);
        }
        SyncAnimation(restart: true);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        Load();
        _timer.Start();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _timer.Stop();
        DisposeClips();
        base.OnDetachedFromVisualTree(e);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == PetPathProperty) Load();
        else if (change.Property == StateProperty)
        {
            if (State is "failed" or "waiting" or "running" or "review") _reaction = null;
            SyncAnimation();
        }
        else if (change.Property == IdleModeProperty || change.Property == IdleSecondsProperty) _idleStarted = DateTime.UtcNow;
    }

    private void DisposeClips()
    {
        foreach (var clip in _clips.Values) clip.Dispose();
        _clips.Clear();
    }

    private void Load()
    {
        var path = string.IsNullOrWhiteSpace(PetPath) ? PetCatalog.DefaultPetDirectory : PetPath;
        var pet = PetCatalog.Load(path) ?? PetCatalog.Load(PetCatalog.DefaultPetDirectory);
        DisposeClips();
        if (pet is null)
        {
            _pet = null;
            _sheet?.Dispose();
            _sheet = null;
            _current = null;
            InvalidateVisual();
            return;
        }
        try
        {
            Bitmap? sheet = null;
            if (!string.IsNullOrWhiteSpace(pet.SpritesheetPath) && File.Exists(pet.SpritesheetPath))
                sheet = new Bitmap(pet.SpritesheetPath);
            _sheet?.Dispose();
            (_pet, _sheet) = (pet, sheet);
        }
        catch (Exception error) when (error is IOException or ArgumentException or InvalidOperationException)
        {
            Log.Warning($"Could not load pet {pet.SpritesheetPath}: {error.Message}");
        }
        _reaction = null;
        _frame = 0;
        _elapsed = 0;
        _current = null;
        SyncAnimation(restart: true);
    }

    private void SyncAnimation(bool restart = false)
    {
        var target = DragAnimation ?? (_reaction != null && DateTime.UtcNow < _reactionUntil ? _reaction : State);
        Animate(target, restart);
    }

    private void Animate(string animation, bool restart = false)
    {
        var resolved = ResolveAnimation(animation);
        if (resolved is null) return;
        if (restart || _current is null || resolved.Key != _current.Key || resolved.Row != _current.Row || resolved.Clip != _current.Clip)
        {
            _animation = resolved.Key;
            _current = resolved;
            _frame = 0;
            _elapsed = 0;
            if (_animation == "idle") _idleStarted = DateTime.UtcNow;
        }
        _look = null;
        InvalidateVisual();
    }

    private ResolvedAnimation? ResolveAnimation(string requested)
    {
        var candidates = FallbackChains.TryGetValue(requested, out var chain) ? chain : [requested, "idle"];
        foreach (var key in candidates)
        {
            if (TryResolveSingle(key) is { } found) return found;
        }
        return TryResolveSingle("idle");
    }

    private ResolvedAnimation? TryResolveSingle(string key)
    {
        // 1. Custom animation from pet.json or <pet>/actions/<key>.(gif|webp|png)
        if (_pet?.Animations is { } map && map.TryGetValue(key, out var custom))
        {
            if (!string.IsNullOrWhiteSpace(custom.File) && File.Exists(custom.File))
            {
                if (GetOrLoadClip(custom) is { Frames.Count: > 0 } clip)
                {
                    var durs = custom.Durations is { Length: > 0 } customDurs && customDurs.Length == clip.Frames.Count
                        ? customDurs
                        : clip.Durations;
                    return new ResolvedAnimation(key, null, clip, durs, custom.Loop, custom.Scale);
                }
            }
            if (custom.Row is { } customRow && _sheet != null)
            {
                var durs = custom.Durations is { Length: > 0 } ? custom.Durations : [140, 140, 140, 140];
                return new ResolvedAnimation(key, customRow, null, durs, custom.Loop, custom.Scale);
            }
        }

        // 2. Built-in Codex 9-row spritesheet
        if (_sheet != null && PetAnimations.All.TryGetValue(key, out var stock))
            return new ResolvedAnimation(key, stock.Row, null, stock.Durations, Loop: true, Scale: 1.0);

        return null;
    }

    private AnimatedClip? GetOrLoadClip(PetCustomAnimation custom)
    {
        var file = custom.File!;
        if (_clips.TryGetValue(file, out var cached)) return cached;
        try
        {
            var clip = DecodeClip(file, custom.Loop, custom.Scale);
            if (clip != null) _clips[file] = clip;
            return clip;
        }
        catch (Exception error)
        {
            Log.Warning($"Could not decode pet clip {file}: {error.Message}");
            return null;
        }
    }

    private static AnimatedClip? DecodeClip(string file, bool loop, double scale)
    {
        using var stream = File.OpenRead(file);
        using var codec = SKCodec.Create(stream);
        if (codec == null)
        {
            // Fallback to plain static image via Avalonia Bitmap
            var single = new Bitmap(file);
            return new AnimatedClip { Frames = [single], Durations = [500], Loop = loop, Scale = scale };
        }

        var info = new SKImageInfo(codec.Info.Width, codec.Info.Height, SKColorType.Bgra8888, SKAlphaType.Premul);
        var frameCount = Math.Max(1, codec.FrameCount);
        var frameInfos = codec.FrameInfo;
        var frames = new List<Bitmap>(frameCount);
        var durations = new int[frameCount];

        // Track the last frame index that depends on each frame via RequiredFrame,
        // so we only retain prerequisite SKBitmaps while needed and avoid double-blending ghosting.
        var lastNeededBy = new int[frameCount];
        Array.Fill(lastNeededBy, -1);
        for (int i = 0; i < frameCount && i < frameInfos.Length; i++)
        {
            var req = frameInfos[i].RequiredFrame;
            if (req >= 0 && req < i && i > lastNeededBy[req])
                lastNeededBy[req] = i;
        }

        var retained = new Dictionary<int, SKBitmap>();
        byte[]? rowBuf = null;
        try
        {
            for (int i = 0; i < frameCount; i++)
            {
                var fi = i < frameInfos.Length ? frameInfos[i] : default;
                var duration = fi.Duration > 0 ? fi.Duration : 100;
                durations[i] = Math.Clamp(duration, 20, 4000);

                var current = new SKBitmap(info);
                try
                {
                    var req = i < frameInfos.Length ? fi.RequiredFrame : -1;
                    SKCodecOptions opts;
                    if (req >= 0 && req < i && retained.TryGetValue(req, out var priorBmp))
                    {
                        priorBmp.CopyTo(current);
                        opts = new SKCodecOptions(i, req);
                    }
                    else
                    {
                        current.Erase(SKColors.Transparent);
                        opts = new SKCodecOptions(i);
                    }

                    var res = codec.GetPixels(info, current.GetPixels(), opts);
                    if (res is not (SKCodecResult.Success or SKCodecResult.IncompleteInput) && frames.Count > 0 && req >= 0 && retained.TryGetValue(req, out var fallbackBmp))
                    {
                        fallbackBmp.CopyTo(current);
                    }

                    frames.Add(ToAvaloniaBitmap(current, ref rowBuf));

                    if (lastNeededBy[i] > i)
                    {
                        retained[i] = current;
                        current = null;
                    }
                }
                finally
                {
                    current?.Dispose();
                }

                // Release prerequisite bitmaps that are no longer referenced by any later frame
                if (retained.Count > 0)
                {
                    List<int>? expired = null;
                    foreach (var key in retained.Keys)
                    {
                        if (lastNeededBy[key] <= i)
                        {
                            expired ??= [];
                            expired.Add(key);
                        }
                    }
                    if (expired != null)
                    {
                        foreach (var key in expired)
                        {
                            retained[key].Dispose();
                            retained.Remove(key);
                        }
                    }
                }
            }
        }
        finally
        {
            foreach (var bmp in retained.Values) bmp.Dispose();
            retained.Clear();
        }

        return new AnimatedClip { Frames = frames, Durations = durations, Loop = loop, Scale = scale };
    }

    private static WriteableBitmap ToAvaloniaBitmap(SKBitmap sk, ref byte[]? rowBuf)
    {
        var wb = new WriteableBitmap(
            new PixelSize(sk.Width, sk.Height),
            new Vector(96, 96),
            Avalonia.Platform.PixelFormat.Bgra8888,
            AlphaFormat.Premul);
        using var fb = wb.Lock();
        var srcBase = sk.GetPixels();
        var dstBase = fb.Address;
        var copyRow = Math.Min(sk.RowBytes, fb.RowBytes);
        if (rowBuf == null || rowBuf.Length < copyRow)
            rowBuf = new byte[copyRow];
        for (int y = 0; y < sk.Height; y++)
        {
            Marshal.Copy(srcBase + y * sk.RowBytes, rowBuf, 0, copyRow);
            Marshal.Copy(rowBuf, 0, dstBase + y * fb.RowBytes, copyRow);
        }
        return wb;
    }

    private void SpawnParticles(PetEffect effect)
    {
        var count = effect == PetEffect.PetHearts ? 5 : effect == PetEffect.Sparkles ? 7 : 0;
        if (count == 0) return;
        var w = Bounds.Width > 0 ? Bounds.Width : 132;
        var h = Bounds.Height > 0 ? Bounds.Height : 143;
        Color[] palette = effect == PetEffect.PetHearts
            ? [Color.FromArgb(235, 255, 138, 198), Color.FromArgb(235, 166, 224, 255), Color.FromArgb(235, 212, 168, 255)]
            : [Color.FromArgb(240, 148, 226, 255), Color.FromArgb(240, 206, 178, 255), Color.FromArgb(240, 255, 244, 184)];
        for (int i = 0; i < count; i++)
        {
            _particles.Add(new Particle
            {
                X = w * (0.24 + _rng.NextDouble() * 0.52),
                Y = h * (0.14 + _rng.NextDouble() * 0.24),
                Vx = (_rng.NextDouble() - 0.5) * 26,
                Vy = -(22 + _rng.NextDouble() * 24),
                Size = effect == PetEffect.PetHearts ? 6 + _rng.NextDouble() * 4 : 4.5 + _rng.NextDouble() * 4,
                Age = 0,
                Life = 0.85 + _rng.NextDouble() * 0.55,
                IsHeart = effect == PetEffect.PetHearts && i % 2 == 0,
                Color = palette[i % palette.Length],
            });
        }
    }

    private void Tick()
    {
        if (_pet is null || !IsEffectivelyVisible) return;
        var now = DateTime.UtcNow;
        var dt = Math.Clamp((now - _lastTick).TotalSeconds, 0.001, 0.25);
        _lastTick = now;

        // Expire temporary reaction cleanly
        if (_reaction != null && now >= _reactionUntil)
        {
            _reaction = null;
            SyncAnimation();
        }

        // Smooth edge-dock slide interpolation
        var targetSlide = _edgeTucked && _edgeDockSide != 0 && DragAnimation == null ? 1.0 : 0.0;
        _edgeSlide += (targetSlide - _edgeSlide) * Math.Min(1.0, dt * 11.0);
        if (Math.Abs(targetSlide - _edgeSlide) < 0.005) _edgeSlide = targetSlide;

        // Advance elastic effect
        if (_effect != PetEffect.None)
        {
            _effectAge += dt;
            if (_effectAge >= _effectDuration) _effect = PetEffect.None;
        }

        // Advance floating particles
        for (int i = _particles.Count - 1; i >= 0; i--)
        {
            var p = _particles[i];
            p.Age += dt;
            if (p.Age >= p.Life) { _particles.RemoveAt(i); continue; }
            p.X += p.Vx * dt;
            p.Y += p.Vy * dt;
            p.Vy *= 0.97;
        }

        if (_current is { } anim && anim.Durations.Length > 0)
        {
            _elapsed += dt * 1000.0;
            var total = anim.Durations.Sum();
            if (total > 0)
            {
                if (anim.Loop)
                {
                    _elapsed %= total;
                    while (_elapsed >= anim.Durations[_frame])
                    {
                        _elapsed -= anim.Durations[_frame];
                        _frame = (_frame + 1) % anim.Durations.Length;
                    }
                }
                else
                {
                    while (_frame < anim.Durations.Length - 1 && _elapsed >= anim.Durations[_frame])
                    {
                        _elapsed -= anim.Durations[_frame];
                        _frame++;
                    }
                }
            }
            if (_animation == "idle" && _reaction == null && (IdleMode == "never" || (IdleMode == "timed" && (now - _idleStarted).TotalSeconds >= IdleSeconds)))
            {
                _frame = 0;
                _elapsed = 0;
            }
        }

        UpdateLook(now);
        InvalidateVisual();
    }

    private void UpdateLook(DateTime now)
    {
        _look = null;
        if (_pet?.SpriteVersion != 2 || _animation != "idle" || _reaction != null || _current?.Clip != null || CursorPosition?.Invoke() is not { } pointer) return;
        if (pointer != _lastPointer) { _lastPointer = pointer; _lastPointerMove = now; }
        if ((now - _lastPointerMove).TotalSeconds >= 5 || TopLevel.GetTopLevel(this) is not { } top) return;
        var center = this.PointToScreen(new Point(Bounds.Width / 2, Bounds.Height / 2));
        double dx = pointer.X - center.X, dy = pointer.Y - center.Y;
        var distance = Math.Sqrt(dx * dx + dy * dy);
        var screenHeight = top.Screens?.ScreenFromPoint(center)?.Bounds.Height ?? 1080;
        if (distance <= 0 || distance >= screenHeight / 2.0) return;
        var angle = (Math.Atan2(dx, -dy) * 180 / Math.PI + 360) % 360;
        _look = (int)(angle / 22.5 + 0.5) % 16;
    }

    public override void Render(DrawingContext context)
    {
        if (_pet is null || _current is null) return;

        // Compute elastic transform (anchored at bottom-center feet)
        double scaleX = 1.0, scaleY = 1.0, offsetY = 0.0;
        if (_effect == PetEffect.Bounce && _effectDuration > 0)
        {
            var t = _effectAge / _effectDuration;
            var damp = Math.Exp(-4.5 * t);
            var wave = Math.Sin(t * Math.PI * 3.0) * damp;
            scaleX = 1.0 - 0.08 * wave;
            scaleY = 1.0 + 0.09 * wave;
            offsetY = -Math.Max(0, Math.Sin(t * Math.PI * 2.0)) * 7.0 * damp;
        }
        else if (_effect == PetEffect.PetHearts && _effectDuration > 0)
        {
            var t = _effectAge / _effectDuration;
            var damp = Math.Exp(-2.2 * t);
            var squish = Math.Sin(t * Math.PI * 4.0) * damp;
            scaleX = 1.0 + 0.055 * squish;
            scaleY = 1.0 - 0.055 * squish;
        }

        // Smooth edge-dock horizontal tuck (slides ~48% toward screen border)
        var edgeOffsetX = _edgeDockSide * _edgeSlide * Bounds.Width * 0.48;

        Rect target;
        using (context.PushRenderOptions(new RenderOptions { BitmapInterpolationMode = BitmapInterpolationMode.HighQuality }))
        {
            if (_current.Clip is { Frames.Count: > 0 } clip)
            {
                var idx = Math.Clamp(_frame, 0, clip.Frames.Count - 1);
                var frameBmp = clip.Frames[idx];
                var fw = Math.Max(1.0, frameBmp.PixelSize.Width);
                var fh = Math.Max(1.0, frameBmp.PixelSize.Height);
                var scale = Math.Min(Bounds.Width / fw, Bounds.Height / fh) * _current.Scale;
                var w = fw * scale * scaleX;
                var h = fh * scale * scaleY;
                target = new Rect((Bounds.Width - w) / 2 + edgeOffsetX, Bounds.Height - h + offsetY, w, h);
                context.DrawImage(frameBmp, new Rect(0, 0, fw, fh), target);
            }
            else if (_sheet != null && _current.Row is { } animRow)
            {
                var (row, column) = _look is { } look ? (9 + look / 8, look % 8) : (animRow, _frame);
                var source = new Rect(column * PetInfo.FrameWidth, row * PetInfo.FrameHeight, PetInfo.FrameWidth, PetInfo.FrameHeight);
                var scale = Math.Min(Bounds.Width / PetInfo.FrameWidth, Bounds.Height / PetInfo.FrameHeight) * _current.Scale;
                var w = PetInfo.FrameWidth * scale * scaleX;
                var h = PetInfo.FrameHeight * scale * scaleY;
                target = new Rect((Bounds.Width - w) / 2 + edgeOffsetX, Bounds.Height - h + offsetY, w, h);
                context.DrawImage(_sheet, source, target);
            }
        }

        // Draw floating hearts / starlight sparkles
        foreach (var p in _particles)
        {
            var alpha = (byte)(p.Color.A * Math.Clamp(1.0 - p.Age / p.Life, 0.0, 1.0));
            if (alpha < 6) continue;
            var brush = new SolidColorBrush(Color.FromArgb(alpha, p.Color.R, p.Color.G, p.Color.B));
            var px = p.X + edgeOffsetX;
            var py = p.Y;
            if (p.IsHeart) DrawHeart(context, brush, px, py, p.Size);
            else DrawSparkle(context, brush, px, py, p.Size);
        }
    }

    private static void DrawSparkle(DrawingContext ctx, IBrush brush, double cx, double cy, double r)
    {
        var inner = r * 0.28;
        var geo = new StreamGeometry();
        using (var g = geo.Open())
        {
            g.BeginFigure(new Point(cx, cy - r), isFilled: true);
            g.LineTo(new Point(cx + inner, cy - inner));
            g.LineTo(new Point(cx + r, cy));
            g.LineTo(new Point(cx + inner, cy + inner));
            g.LineTo(new Point(cx, cy + r));
            g.LineTo(new Point(cx - inner, cy + inner));
            g.LineTo(new Point(cx - r, cy));
            g.LineTo(new Point(cx - inner, cy - inner));
            g.EndFigure(true);
        }
        ctx.DrawGeometry(brush, null, geo);
    }

    private static void DrawHeart(DrawingContext ctx, IBrush brush, double cx, double cy, double r)
    {
        var geo = new StreamGeometry();
        using (var g = geo.Open())
        {
            g.BeginFigure(new Point(cx, cy + r * 0.72), isFilled: true);
            g.CubicBezierTo(new Point(cx - r * 1.15, cy + r * 0.05), new Point(cx - r * 0.95, cy - r * 0.95), new Point(cx, cy - r * 0.28));
            g.CubicBezierTo(new Point(cx + r * 0.95, cy - r * 0.95), new Point(cx + r * 1.15, cy + r * 0.05), new Point(cx, cy + r * 0.72));
            g.EndFigure(true);
        }
        ctx.DrawGeometry(brush, null, geo);
    }
}
