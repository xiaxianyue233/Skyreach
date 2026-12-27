using System.Collections.ObjectModel;
using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives.PopupPositioning;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Skyreach.App.Services;
using Skyreach.App.ViewModels;
using Skyreach.Core.Chat;
using Skyreach.Core.Diagnostics;
using Skyreach.Core.Pets;
using static Skyreach.Core.Localization.Localizer;

namespace Skyreach.App.Views;

public partial class OverlayWindow : Window
{
    private readonly AppHost _host = null!;
    private readonly OverlayViewModel _vm = null!;
    private readonly DispatcherTimer _autoHideTimer;
    private readonly DispatcherTimer _focusTimer;
    private readonly DispatcherTimer _geometryTimer;
    private readonly DispatcherTimer _viewTimer;
    private readonly DispatcherTimer _trimTimer;
    private (int X, int Y)? _lastCursor;
    private nint _lastForeground;
    private DateTime _attentionUntil;
    // The mouse was over the full view, and then the view moved and not the mouse.
    private bool _wasInside;
    private DateTime? _leftBehindAt;
    private DateTime _stillAt;
    private double _contentWidth, _openedWidth = double.NaN;
    /// <summary>The width of the views that the user chose, also while a view has less room or only the pet shows.</summary>
    private double ChosenWidth => _contentWidth > 0 && (!_vm.IsContentVisible || Width == _openedWidth) ? _contentWidth : Width;
    private bool _placed;
    /// <summary>A grip drag: where it started, and the width and conversation height then.</summary>
    private sealed record ResizeDrag(PixelPoint Start, double Width, double Height, bool Horizontal, bool Vertical);
    private ResizeDrag? _resizeStart;
    private readonly MenuFlyout ModelMenu = new() { Placement = PlacementMode.BottomEdgeAlignedLeft };
    private readonly ObservableCollection<Control> _modelItems = [];
    private readonly MenuFlyout PetMenu = new() { Placement = PlacementMode.Pointer };
    private readonly ObservableCollection<Control> _petMenuItems = [];
    private readonly DispatcherTimer _petToastTimer;
    private readonly Random _petRng = new();
    private bool _wasOverPet;
    private DateTime _lastHoverGreetAt, _lastPetAt, _lastPeekToastAt, _edgeDockIdleSince;
    private double _petStrokeLastX, _petStrokeDist;
    private int _petStrokeDir, _petStrokeFlips;
    private DateTime _petStrokeAt;

    public OverlayWindow()
    {
        InitializeComponent();
        _autoHideTimer = new DispatcherTimer();
        _autoHideTimer.Tick += (_, _) => { _autoHideTimer.Stop(); TryAutoHide(); };
        // Remember the app the user was in, so focus can go back to it after typing here.
        _focusTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(75) };
        _focusTimer.Tick += (_, _) => _host?.Platform.Desktop.RememberForegroundWindow(OwnHandles());
        _geometryTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        _geometryTimer.Tick += (_, _) => { _geometryTimer.Stop(); SaveGeometry(); };
        _viewTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(80) };
        _viewTimer.Tick += (_, _) => UpdateView();
        _trimTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(30) };
        _trimTimer.Tick += (_, _) => TrimHeight();
        _petToastTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2.6) };
        _petToastTimer.Tick += (_, _) => { _petToastTimer.Stop(); PetToast.IsVisible = false; };
    }

    public OverlayWindow(AppHost host, OverlayViewModel vm) : this()
    {
        _host = host;
        _vm = vm;
        PropertyChanged += (_, e) =>
        {
            if (e.Property == WindowStateProperty && WindowState == WindowState.Minimized) vm.StopWatching();
            if (e.Property == WindowStateProperty || e.Property == IsVisibleProperty) FollowOverlay();
        };
        void FollowOverlay() => vm.OverlayShown = IsVisible && WindowState != WindowState.Minimized;
        FollowOverlay();
        DataContext = vm;
        vm.OwnWindows = OwnHandles;
        vm.RevealRequested += Reveal;
        vm.HideRequested += Hide;
        vm.HistoryChanged += () => Dispatcher.UIThread.Post(() =>
        {
            Transcript.ClearSelection();
            ReplyScroller.ScrollToEnd();
        }, DispatcherPriority.Background);
        vm.InterimReplies.CollectionChanged += (_, e) =>
        {
            // A selection counts blocks, and the ones after these move up.
            if (e.Action == System.Collections.Specialized.NotifyCollectionChangedAction.Reset) Transcript.ClearSelection();
            else ScrollReplyToEnd();
        };
        vm.TaskTextChanged += ScrollTaskDetails;
        TaskDetails.KeyDown += (_, e) =>
        {
            if (e.Key != Key.Escape || e.Handled) return;
            e.Handled = true;
            vm.CloseTaskCommand.Execute(null);
        };
        TaskTitle.Tapped += (_, _) => vm.ToggleTaskRequestCommand.Execute(null);
        vm.PropertyChanged += (_, e) =>
        {
            // The text below gets less room. Someone who follows its end goes on seeing it.
            if (e.PropertyName == nameof(OverlayViewModel.TaskRequestOpen) && vm.TaskIsRunning && TaskTextAtEnd)
                Dispatcher.UIThread.Post(TaskScroller.ScrollToEnd, DispatcherPriority.Background);
        };
        // Once the panel has its place and height.
        foreach (var part in SmallView.Children.Concat(Notices.Children)) part.PropertyChanged += (_, e) => { if (e.Property == IsVisibleProperty) ShapeSmallView(); };
        vm.AutoHideRequested += ScheduleAutoHide;
        AddHandler(Controls.ReplyView.LinkClickedEvent, (_, e) => vm.OpenLink(e.Url));
        AddHandler(Controls.ChatPictures.ViewRequestedEvent, (_, e) => ImageViewerWindow.Open(this, e.Pictures, e.Index));
        // Give focus back to the app the user typed from, but only if the overlay still has it:
        // a send can take seconds, and the user may have switched windows meanwhile.
        vm.RestoreFocusRequested += () => { if (IsActive) _host.Platform.Desktop.RestoreForegroundWindow(); };
        vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(OverlayViewModel.ModelState) or nameof(OverlayViewModel.ModelLoadError)) BuildModelMenu();
            else if (e.PropertyName == nameof(OverlayViewModel.ComposerHint)) UpdateKeycaps();
            else if (e.PropertyName is nameof(OverlayViewModel.EndedOpen) or nameof(OverlayViewModel.HasTasks) or nameof(OverlayViewModel.ShowTasks) or nameof(OverlayViewModel.ShowEndedTasks) or nameof(OverlayViewModel.HasOpenTask) && vm.IsExpanded) FitConversation();
            else if (e.PropertyName == nameof(OverlayViewModel.IsReplyPending) && vm.IsReplyPending) Transcript.ClearSelection();
            else if (e.PropertyName == nameof(OverlayViewModel.FitsText)) ShapeSmallView();
            else if (e.PropertyName == nameof(OverlayViewModel.PetPath)) ApplyPetTheme();
            else if (e.PropertyName == nameof(OverlayViewModel.ReplyText)) ScrollReplyToEnd();
            else if (e.PropertyName == nameof(OverlayViewModel.Caption))
                FollowVoice();
        };
        Pet.CursorPosition = () => _host.Platform.Desktop.TryGetCursorPosition(out var x, out var y) ? (x, y) : null;
        vm.PetCelebrated += action => Dispatcher.UIThread.Post(() =>
            TriggerPetInteraction(action, 1.9, Controls.PetEffect.Sparkles, showToast: false));
        WireDrag(Header);
        WireDrag(Pet);
        WirePetInteractions();
        ShowSide(right: false, top: false, always: true);
        ApplyPetTheme();
        // A click on the small view opens the full one, also when the mouse did not move. Its buttons take their own clicks.
        Panel.PointerPressed += (_, e) =>
        {
            if (!vm.IsSmallView || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
            e.Handled = true;
            SetView(expanded: true, content: true);
        };
        Input.GotFocus += (_, _) => Transcript.ClearSelection();
        // Before the box itself, which takes Enter for a new line.
        Input.AddHandler(KeyDownEvent, OnInputKeyDown, RoutingStrategies.Tunnel);
        Input.PastingFromClipboard += async (_, e) =>
        {
            e.Handled = true;
            await PasteAsync(Clipboard);
        };
        AddHandler(Controls.SentMessage.AttachmentClickedEvent, (_, e) => vm.ShowAttachment(e.Attachment));
        ActiveTaskItems.SizeChanged += (_, e) =>
        {
            if (!e.HeightChanged) return;
            vm.ActiveTasksHeight = e.NewSize.Height;
            if (vm.IsExpanded) FitConversation();
        };
        EndedTaskItems.SizeChanged += (_, e) =>
        {
            if (!e.HeightChanged) return;
            vm.EndedTasksHeight = e.NewSize.Height;
            if (vm.IsExpanded) FitConversation();
        };
        Composer.SizeChanged += (_, e) => { if (e.HeightChanged && vm.IsExpanded) FitConversation(); };
        // The window is not resizable by the system (that would stop it sizing to its content),
        // so the grips resize it themselves. They are on the edges away from the pet (see ShowSide): one sets
        // the width, one the conversation's height, and the corner between them both.
        WireResizeGrip(ResizeGrip, horizontal: true, vertical: false);
        WireResizeGrip(TopGrip, horizontal: false, vertical: true);
        WireResizeGrip(CornerGrip, horizontal: true, vertical: true);
        AgentButton.Flyout = ModelMenu;
        ModelMenu.ItemsSource = _modelItems;
        ModelMenu.Opening += (_, _) =>
        {
            BuildModelMenu();
            _vm.RefreshModelOptions();
        };
        Deactivated += (_, _) => Controls.UsageRing.Current?.Close();
        SetValue(Controls.UsageRing.MouseProperty, MousePosition);
        PositionChanged += (_, _) => { FollowPosition(); _geometryTimer.Start(); };
        // A screen was removed, or has another size or scaling.
        Screens.Changed += (_, _) => Dispatcher.UIThread.Post(() => Place());
        ScalingChanged += (_, _) => Dispatcher.UIThread.Post(() => Place());
        Resized += (_, _) =>
        {
            // A native resize during a window drag can turn off automatic height even
            // with CanResize=false. Only the conversation has a user-chosen height.
            if (SizeToContent == SizeToContent.Height) return;
            SizeToContent = SizeToContent.Height;
            InvalidateMeasure();
        };
        SizeChanged += (_, _) => { if (!_takingAlong) Place(); };
        Instance.LanguageChanged += () => Dispatcher.UIThread.Post(() =>
        {
            BuildModelMenu();
            UpdateKeycaps();
            Infrastructure.AccessibleNames.FromToolTips(this);
        }, DispatcherPriority.Background);
        BuildModelMenu();
        UpdateKeycaps();
    }

    /// <summary>Skip restoring the saved position (used when rendering snapshots off-screen).</summary>
    public bool KeepPosition { get; set; }

    public IReadOnlySet<nint> OwnHandles()
    {
        var handles = new HashSet<nint>();
        if (Application.Current?.ApplicationLifetime is Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime desktop)
            foreach (var window in desktop.Windows)
                if (window.TryGetPlatformHandle()?.Handle is { } handle) handles.Add(handle);
        return handles;
    }

    protected override void OnOpened(EventArgs e)
    {
        base.OnOpened(e);
        if (!_placed) { _placed = true; if (!KeepPosition) RestoreGeometry(); }
        else Place();
        if (KeepPosition)
        {
            // Windows places a no-activate window itself on first show; move it after that.
            Position = new PixelPoint(-30000, -30000);
            Dispatcher.UIThread.Post(() => Position = new PixelPoint(-30000, -30000), DispatcherPriority.Background);
        }
        Dispatcher.UIThread.Post(() => Infrastructure.AccessibleNames.FromToolTips(this), DispatcherPriority.Background);
        _focusTimer.Start();
        // Snapshots show the full view; the live overlay follows the mouse.
        if (KeepPosition) SetView(expanded: true, content: true);
        else _viewTimer.Start();
    }

    protected override void OnClosing(WindowClosingEventArgs e)
    {
        SaveGeometry();
        base.OnClosing(e);
    }

    private bool _closed;

    protected override void OnClosed(EventArgs e)
    {
        _closed = true;
        _autoHideTimer.Stop();
        _focusTimer.Stop();
        base.OnClosed(e);
    }

    public new void Hide()
    {
        _vm.StopWatching();
        _vm.KeepExpanded = false;
        _focusTimer.Stop();
        base.Hide();
    }

    /// <summary>Stays hidden, because the first setup is not done.</summary>
    public bool IsHeld { get; set; }

    public void Reveal()
    {
        if (IsHeld) return;
        // A reply that ends while Skyreach quits still reports its result.
        if (_closed) return;
        _autoHideTimer.Stop();
        if (!IsVisible)
        {
            Show();
            _focusTimer.Start();
        }
        if (KeepPosition) return;
        BringToFront();
        Place();
    }

    /// <summary>The user asks for the overlay, such as in the tray. Opens the full view for a while, wherever the mouse is.</summary>
    public void ShowFull()
    {
        if (IsHeld || _closed) return;
        Reveal();
        // First the place of the pet, then the view beside it.
        SetView(expanded: true, content: true);
        var now = DateTime.UtcNow;
        (_openedAt, _openUntil, _attentionUntil) = (now, now + AskedLinger, now + AskedLinger);
    }

    private static readonly TimeSpan AskedLinger = TimeSpan.FromSeconds(10);
    private DateTime _openedAt, _openUntil;

    private nint Handle => TryGetPlatformHandle()?.Handle ?? 0;

    private void BringToFront()
    {
        // Without taking the focus from a game.
        _host.Platform.Desktop.BringToFront(Handle);
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
    }

    private DateTime _checkedAt;
    private nint _raisedOver, _frontWhileMinimized;

    /// <summary>
    /// The overlay has no taskbar button, so nothing else would bring it back when it is minimized, below a game or off the screen.
    /// </summary>
    private void StayVisible(nint foreground)
    {
        var now = DateTime.UtcNow;
        if (now - _checkedAt < CheckEvery) return;
        _checkedAt = now;
        var other = foreground != 0 && !OwnHandles().Contains(foreground);
        if (WindowState == WindowState.Minimized)
        {
            // Show desktop minimizes it too. It stays so until the user goes on in a window.
            var goesOn = other && !_host.Platform.Desktop.IsDesktop(foreground);
            if (goesOn && _frontWhileMinimized == foreground)
            {
                Log.Info("Restoring the minimized overlay");
                BringToFront();
                Place();
            }
            _frontWhileMinimized = goesOn ? foreground : 0;
            return;
        }
        _frontWhileMinimized = 0;
        if (!_host.Platform.Desktop.IsCovered(Handle)) _raisedOver = 0;
        // Once for each window in front, so two windows that both want to be on top do not fight.
        else if (_raisedOver != foreground || foreground == 0)
        {
            Log.Info("The overlay was below another window; bringing it to the front");
            _raisedOver = foreground;
            _host.Platform.Desktop.BringToFront(Handle);
        }
        Place();
    }

    internal TimeSpan CheckEvery = TimeSpan.FromSeconds(1);

    private void ScheduleAutoHide(int delayMs)
    {
        if (!_vm.AutoHide) return;
        _autoHideTimer.Stop();
        _autoHideTimer.Interval = TimeSpan.FromMilliseconds(Math.Max(delayMs, 1));
        _autoHideTimer.Start();
    }

    private void TryAutoHide()
    {
        if (!_vm.AutoHide || !IsVisible) return;
        if (!_vm.CanAutoHide || IsPointerOver || Controls.UsageRing.Current != null || IsActive || ImageViewerWindow.IsOpen) { ScheduleAutoHide(3_000); return; }
        Hide();
    }

    // ------------------------------------------------------------------
    // Views, chosen by where the mouse is:
    // - only the pet, while the mouse is elsewhere and nothing is going on;
    // - the small view (subtitle rows, no controls) while the mouse is over the pet, and for
    //   a few seconds around anything going on (a reply, reading aloud, dictation, an error);
    // - the full view (header, conversation and composer beside the pet) once the mouse
    //   moves over the small view. It stays while the mouse is within reach of the window.

    private static readonly TimeSpan AttentionLinger = TimeSpan.FromSeconds(5);

    protected override void OnPointerEntered(PointerEventArgs e)
    {
        base.OnPointerEntered(e);
        _autoHideTimer.Stop();
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);
        if (_vm.AutoHide) ScheduleAutoHide(4_000);
    }

    /// <summary>Where the mouse is and which window is in front. Tests set their own.</summary>
    internal Func<(int X, int Y)?>? CursorSource;
    internal Func<nint>? ForegroundSource;

    private (int X, int Y)? MousePosition() => CursorSource != null ? CursorSource() : _host.Platform.Desktop.TryGetCursorPosition(out var x, out var y) ? (x, y) : null;

    internal void UpdateView()
    {
        // A minimized window (Show desktop) reports no real position; changing views then
        // would move the bottom edge.
        if (!IsVisible || _resizeStart is not null || _move is not null) return;
        var foreground = ForegroundSource?.Invoke() ?? _host.Platform.Desktop.ForegroundWindow();
        if (!KeepPosition) StayVisible(foreground);
        if (WindowState == WindowState.Minimized) return;
        var cursor = MousePosition();
        var moved = cursor != _lastCursor;
        _lastCursor = cursor;
        var now = DateTime.UtcNow;
        if (_vm.NeedsAttention) _attentionUntil = now + AttentionLinger;
        var attention = now < _attentionUntil;
        // Another app became active (Alt+Tab, a taskbar click): the overlay stays on top of
        // everything, so the full view must not cover the window the user switched to.
        var switchedAway = foreground != _lastForeground && foreground != 0 && !OwnHandles().Contains(foreground);
        _lastForeground = foreground;

        if (_vm.IsExpanded)
        {
            // A click in the tray moves the focus once or twice itself.
            if (switchedAway && !_vm.KeepExpanded && now - _openedAt > TimeSpan.FromSeconds(1.5))
            {
                _openUntil = default;
                Log.Info("Another window became active; leaving the full view");
                SetView(expanded: false, content: attention);
                return;
            }
            var inside = cursor is { } c && Inflated(ScreenRect(this), 0.05).Contains(new PixelPoint(c.Item1, c.Item2));
            if (KeepFullView() || inside)
            {
                (_wasInside, _leftBehindAt) = (inside, null);
                // From here on the mouse decides.
                if (inside && _openUntil != default) _openUntil = _attentionUntil = default;
                return;
            }
            if (now < _openUntil) return;
            // The panel became smaller and moved away from under the mouse.
            if (_wasInside && !moved) _leftBehindAt = _stillAt = now;
            _wasInside = false;
            if (!moved) _stillAt = now;
            // Task rows resize as work changes. Do not hold a list open outside
            // the hover area for the conversation's resize grace period.
            if (!_vm.HasTasks && _leftBehindAt is { } since && now - since < TimeSpan.FromSeconds(20) && now - _stillAt < TimeSpan.FromSeconds(3)) return;
            _leftBehindAt = null;
            SetView(expanded: false, content: attention);
            if (_vm.AutoHide) ScheduleAutoHide(attention ? 5_000 : 0);
            return;
        }
        var point = cursor is { } p ? new PixelPoint(p.Item1, p.Item2) : (PixelPoint?)null;
        // Near an edge of the screen the pet makes room for the view. The place it comes from still counts.
        var overPet = point is { } at && (ScreenRect(Pet).Contains(at) || !KeepPosition && _placed && PetHome().Contains(at));
        if (overPet) _overPetAt = now;

        // Edge-dock auto-tuck & hover-peek when parked flush against the left or right screen edge
        if (_host?.Settings.PetEdgeDock == true && !KeepPosition && _placed && !_vm.IsExpanded && !_vm.IsContentVisible && !_vm.IsBusy && !_vm.IsDictating && !_vm.StatusIsError && _move == null && !PetMenu.IsOpen
            && ScreenAt(PetHome().Center) is { } dockScreen)
        {
            var margin = (int)(20 * DesktopScaling);
            var side = _home.X <= dockScreen.Bounds.X + margin ? -1
                : _home.X + PetOnlySize.Width >= dockScreen.Bounds.Right - margin ? 1 : 0;
            if (side != 0 && !overPet && !attention)
            {
                if (_edgeDockIdleSince == default) _edgeDockIdleSince = now;
                Pet.SetEdgeDock(side, tucked: now - _edgeDockIdleSince >= TimeSpan.FromSeconds(3.0));
            }
            else
            {
                var wasTucked = Pet.IsEdgeTucked;
                _edgeDockIdleSince = default;
                Pet.SetEdgeDock(side, tucked: false);
                if (wasTucked && overPet)
                {
                    var showPeekLine = now - _lastPeekToastAt >= TimeSpan.FromSeconds(20);
                    if (showPeekLine) _lastPeekToastAt = now;
                    TriggerPetInteraction("edge_peek", 1.5, Controls.PetEffect.Bounce, showToast: showPeekLine);
                }
            }
        }
        else
        {
            _edgeDockIdleSince = default;
            Pet.SetEdgeDock(0, tucked: false);
        }

        // Hover greeting when cursor freshly enters the pet (with gentle cooldown)
        if (overPet && !_wasOverPet && now - _lastHoverGreetAt >= TimeSpan.FromSeconds(7))
        {
            _lastHoverGreetAt = now;
            Pet.PlayReaction("hover", TimeSpan.FromSeconds(1.3));
        }
        _wasOverPet = overPet;

        // Expand only when the mouse moves over the small view, not when the view appears under it. Close to it is enough.
        if (point is { } over && !overPet && moved && _vm.IsContentVisible && Grown(ScreenRect(Panel), SmallViewReach).Contains(over))
        {
            SetView(expanded: true, content: true);
            return;
        }
        _vm.OverSmallView = overPet || point is { } here && _vm.IsContentVisible && ScreenRect(Panel).Contains(here);
        // On its way from the pet to the view, the mouse can be over neither for a moment.
        SetView(expanded: false, content: overPet || attention || now - _overPetAt < PetLinger);
    }

    /// <summary>How far around the small view the mouse opens the full one. A pill is slim, so it makes up for that.</summary>
    private double SmallViewReach => IsPill ? 36 : 14;
    internal bool IsPill => Panel.Classes.Contains("pill");

    /// <summary>The small view has nothing to show but what free mic does.</summary>
    private void ShapeSmallView() => Panel.Classes.Set("pill", _vm.FitsText && SmallFreeMic.IsVisible && SmallView.Children.Count(c => c.IsVisible) == 1 && !Notices.Children.Any(c => c.IsVisible));
    private static readonly TimeSpan PetLinger = TimeSpan.FromMilliseconds(700);
    private DateTime _overPetAt;

    private PixelRect Grown(PixelRect rect, double by)
    {
        var d = (int)Math.Round(by * DesktopScaling);
        return new PixelRect(rect.X - d, rect.Y - d, rect.Width + 2 * d, rect.Height + 2 * d);
    }

    /// <summary>Keep the full view while pinned, while a menu or the usage popup is open, or while a message is being written.</summary>
    internal bool KeepFullView() =>
        _vm.KeepExpanded || ModelMenu.IsOpen || PetMenu.IsOpen || Controls.UsageRing.Current != null || ImageViewerWindow.IsOpen
        || _vm.HasRecording || _vm.HasAttachments || _vm.ComposerText.Trim().Length > 0;

    private void SetView(bool expanded, bool content)
    {
        content |= expanded;
        if (expanded || !content) _vm.OverSmallView = false;
        if (!expanded) Controls.UsageRing.Current?.Close();
        if (expanded == _vm.IsExpanded && content == _vm.IsContentVisible) return;
        // With only the pet showing, narrow the window to it so the empty space beside it
        // does not take the clicks meant for what is underneath.
        if (!content && _vm.IsContentVisible)
        {
            _contentWidth = ChosenWidth;
            MinWidth = 0;
            Width = PetOnlyWidth;
        }
        else if (content && !_vm.IsContentVisible)
        {
            ChooseSides();
            MinWidth = 520;
            FitWidth();
        }
        if (expanded)
        {
            FitConversation();
        }
        _vm.IsContentVisible = content;
        _vm.IsExpanded = expanded;
        if (!KeepPosition && IsVisible)
        {
            // Size and place change together, so the pet stays where it is on the screen.
            UpdateLayout();
            Place();
        }
        if (expanded) Dispatcher.UIThread.Post(() => ReplyScroller.ScrollToEnd(), DispatcherPriority.Background);
        else FollowVoice();
    }

    /// <summary>Not wider than the room beside the pet, which would push the pet away. The chosen width stays for another place.</summary>
    private void FitWidth() => Width = _openedWidth = Math.Clamp(Math.Min(_contentWidth > 0 ? _contentWidth : 700, WidestView(MinWidth)), MinWidth, MaxWidth);

    private void FitConversation()
    {
        // Active tasks come first: all of them are in view as long as the least of everything else fits as well.
        _vm.EndedTasksMaxHeight = LeastEndedHeight;
        _vm.ActiveTasksMaxHeight = Math.Max(LeastTasksHeight, FullViewRoom() + _vm.ActiveTasksRoom - LeastReplyHeight);
        // The finished ones get what the conversation can spare.
        _vm.EndedTasksMaxHeight = Math.Clamp(LeastEndedHeight + FullViewRoom() - MinReplyHeight, LeastEndedHeight, OverlayViewModel.EndedTasksLimit);
        _vm.ReplyMaxHeight = FullReplyMaxHeight();
        // A height chosen with the top edge, else fit the conversation. A task gets the room that its text needs.
        var chosen = _vm.HasOpenTask ? 0 : _host?.Settings.ExpandedReplyHeight ?? 0;
        _vm.ReplyHeight = chosen > 0 ? Math.Min(chosen, _vm.ReplyMaxHeight) : double.NaN;
    }

    /// <summary>The full view may grow up to the top of the screen.</summary>
    private double FullReplyMaxHeight() => Math.Max(_vm.ActiveTasks.Count > 0 ? LeastReplyHeight : MinReplyHeight, FullViewRoom());

    private const double ViewChrome = 228, MinReplyHeight = 200, LeastTasksHeight = 180, LeastEndedHeight = 84;
    /// <summary>What stays of the conversation when the active tasks need the room.</summary>
    private const double LeastReplyHeight = 120;

    /// <summary>What the screen leaves for the conversation. Can be too little, or less than nothing.</summary>
    private double FullViewRoom()
    {
        // The view can be moved to fit, or still be on the screen that the pet was just dragged from. Then this is still about where the pet belongs.
        var anywhere = KeepPosition || !_placed;
        if ((anywhere ? Screens.ScreenFromWindow(this) ?? Screens.Primary : ScreenAt(PetHome().Center)) is not { } screen) return 520;
        var room = (anywhere ? Position.Y + Bounds.Height * DesktopScaling - screen.WorkingArea.Y : HeightFrom(_petOnTop, screen)) / DesktopScaling;
        // Header, status, composer and margins take about this much.
        return room - ViewChrome - _vm.ListRoom - Math.Max(0, Composer.Bounds.Height - 46);
    }

    /// <summary>In the small view, show the latest rows: the words being heard, or the reply while it streams.</summary>
    private void FollowVoice()
    {
        if (!_vm.IsSmallView) return;
        Dispatcher.UIThread.Post(() =>
        {
            // Without a position, start at the beginning. Otherwise the text ends at the word being heard.
            var fromStart = _vm.IsReading && _vm.SpokenText.Length > 0 && _vm.SpokenCharacters == null;
            Subtitle.Offset = new Vector(0, fromStart ? 0 : Math.Max(0, Subtitle.Extent.Height - Subtitle.Viewport.Height));
        }, DispatcherPriority.Background);
    }

    private PixelRect ScreenRect(Visual visual)
    {
        var topLeft = visual.PointToScreen(new Point(0, 0));
        var bottomRight = visual.PointToScreen(new Point(visual.Bounds.Width, visual.Bounds.Height));
        return new PixelRect(topLeft, bottomRight);
    }

    private static PixelRect Inflated(PixelRect rect, double fraction)
    {
        var dx = Math.Max(1, (int)Math.Round(rect.Width * fraction));
        var dy = Math.Max(1, (int)Math.Round(rect.Height * fraction));
        return new PixelRect(rect.X - dx, rect.Y - dy, rect.Width + 2 * dx, rect.Height + 2 * dy);
    }

    private void WireResizeGrip(Control grip, bool horizontal, bool vertical)
    {
        grip.PointerPressed += (_, e) =>
        {
            if (_vm.IsLocked || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
            // Double-click the top edge to let the conversation fit its content again.
            if (vertical && e.ClickCount == 2)
            {
                _host.Store.Update(s => s.ExpandedReplyHeight = 0);
                _vm.ReplyHeight = double.NaN;
                e.Handled = true;
                return;
            }
            _resizeStart = new ResizeDrag(this.PointToScreen(e.GetPosition(this)), Bounds.Width,
                Conversation.Bounds.Height, horizontal, vertical);
            e.Pointer.Capture(grip);
            e.Handled = true;
        };
        grip.PointerMoved += (_, e) =>
        {
            if (_resizeStart is not { } drag) return;
            var at = this.PointToScreen(e.GetPosition(this));
            if (drag.Horizontal)
                Width = Math.Clamp(drag.Width + (_petOnRight ? drag.Start.X - at.X : at.X - drag.Start.X) / DesktopScaling, MinWidth, WidestView(drag.Width));
            if (drag.Vertical)
                // Dragging away from the pet makes it taller; the edge at the pet stays where it is.
                _vm.ReplyHeight = Math.Clamp(drag.Height + (_petOnTop ? at.Y - drag.Start.Y : drag.Start.Y - at.Y) / DesktopScaling, 80, FullReplyMaxHeight());
        };
        grip.PointerReleased += (_, e) => EndResize(e.Pointer);
        grip.PointerCaptureLost += (_, _) => EndResize(null);
    }

    private void EndResize(IPointer? pointer)
    {
        if (_resizeStart is not { } drag) return;
        _resizeStart = null;
        pointer?.Capture(null);
        if (drag.Vertical && !double.IsNaN(_vm.ReplyHeight) && !_vm.HasOpenTask)
            _host.Store.Update(s => s.ExpandedReplyHeight = (int)Math.Round(_vm.ReplyHeight));
        _geometryTimer.Start();
    }

    /// <summary>A move of the overlay: where the mouse, the window and the pet were, and what is dragged.</summary>
    private sealed record MoveDrag((int X, int Y) Cursor, PixelPoint Position, PixelPoint Home, bool ByPet);
    private MoveDrag? _move;
    private bool _moved, _takingAlong;

    /// <summary>
    /// Empty header space and the pet move the overlay. Not with the window move of Windows, which goes beyond the screen.
    /// </summary>
    private void WireDrag(Control grip)
    {
        grip.PointerPressed += (_, e) =>
        {
            if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
            // Buttons handle their own clicks.
            if (grip == Header && e.Source is Visual source && source != Header) return;
            if (grip == Pet && e.ClickCount == 2)
            {
                TriggerPetInteraction("doubleclick", 1.6, Controls.PetEffect.Bounce, showToast: true);
            }
            if (_vm.IsLocked)
            {
                if (grip == Pet) SetView(expanded: true, content: true);
                return;
            }
            if (MousePosition() is not { } cursor) return;
            (_move, _moved) = (new MoveDrag(cursor, Position, HomeOf(Position), grip == Pet), false);
            e.Pointer.Capture(grip);
            e.Handled = true;
        };
        grip.PointerMoved += (_, _) => MoveWithMouse();
        grip.PointerReleased += (_, e) =>
        {
            if (_move == null) return;
            MoveWithMouse();
            EndMove(clicked: true);
            e.Pointer.Capture(null);
        };
        grip.PointerCaptureLost += (_, _) => EndMove(clicked: false);
    }

    private void MoveWithMouse()
    {
        if (_move is not { } move || MousePosition() is not { } cursor) return;
        var (dx, dy) = (cursor.X - move.Cursor.X, cursor.Y - move.Cursor.Y);
        if (!_moved)
        {
            // A hand that shakes a little still clicks.
            if (Math.Max(Math.Abs(dx), Math.Abs(dy)) < 4 * DesktopScaling) return;
            _moved = true;
            if (move.ByPet)
            {
                Pet.DragAnimation = dx < 0 ? "running-left" : "running-right";
                ChatUsageRing.Close();
                // The full view comes along. The small one is only there while the mouse rests on the pet.
                if (!_vm.IsExpanded) SetView(expanded: false, content: false);
            }
        }
        PixelPoint Moved(PixelPoint from) => new(from.X + dx, from.Y + dy);
        // Onto another screen once the mouse is there.
        if (ScreenAt(new PixelPoint(cursor.X, cursor.Y)) is not { } screen) return;
        _home = move.ByPet ? Inside(Moved(move.Home), PetOnlySize, screen.Bounds) : HomeOf(Inside(Moved(move.Position), WindowSize, screen.Bounds));
        if (move.ByPet && _vm.IsExpanded) TakeViewAlong();
        else Place();
    }

    /// <summary>
    /// The full view goes where the pet goes, and is there as it would open there. A window changes its place and size at once, but its picture a
    /// moment later. So another picture comes first, or the pet would flash at the wrong end of the window or be cut off.
    /// </summary>
    private void TakeViewAlong()
    {
        var before = (_petOnRight, _petOnTop, WindowSize);
        var (replyAtEnd, taskAtEnd) = (IsAtEnd(ReplyScroller), _vm.TaskIsRunning && TaskTextAtEnd);
        _takingAlong = true;
        _contentWidth = ChosenWidth;
        ChooseSides();
        FitWidth();
        FitConversation();
        // The window does not get lower with the view, only once the mouse rests. The rest of it below the view is empty.
        if (Bounds.Height > MinHeight + 1) MinHeight = Bounds.Height;
        _trimTimer.Stop();
        _trimTimer.Start();
        UpdateLayout();
        // Someone who reads the end goes on seeing it with less room.
        if (replyAtEnd) ReplyScroller.ScrollToEnd();
        if (taskAtEnd) TaskScroller.ScrollToEnd();
        UpdateLayout();
        _takingAlong = false;
        Place(pictureFirst: before != (_petOnRight, _petOnTop, WindowSize));
    }

    /// <summary>Takes the empty rest of the window away, once the picture without it is there. The view can have changed since the last step.</summary>
    private void TrimHeight()
    {
        _trimTimer.Stop();
        if (_closed) return;
        _host.Platform.Desktop.DrawNow(Handle);
        MinHeight = 0;
        UpdateLayout();
        Place();
    }

    private void EndMove(bool clicked)
    {
        if (_move is not { } move) return;
        _move = null;
        Pet.DragAnimation = null;
        if (_moved)
        {
            if (move.ByPet)
            {
                // Snap cleanly to screen edge when released near left/right edge (for edge-dock peek)
                if (_host?.Settings.PetEdgeDock == true && ScreenAt(PetHome().Center) is { } snapScreen)
                {
                    var snap = (int)(22 * DesktopScaling);
                    if (_home.X - snapScreen.Bounds.X <= snap)
                        _home = new PixelPoint(snapScreen.Bounds.X, _home.Y);
                    else if (snapScreen.Bounds.Right - (_home.X + PetOnlySize.Width) <= snap)
                        _home = new PixelPoint(snapScreen.Bounds.Right - PetOnlySize.Width, _home.Y);
                    _edgeDockIdleSince = DateTime.UtcNow;
                    Place();
                }
                Pet.PlayReaction("drop", TimeSpan.FromSeconds(0.95), Controls.PetEffect.Bounce);
            }
            _geometryTimer.Start();
            // There can be more or less room now.
            if (_vm.IsExpanded) FitConversation();
        }
        else if (move.ByPet && clicked) SetView(expanded: true, content: true);
    }

    private void OnInputKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && !e.KeyModifiers.HasFlag(KeyModifiers.Shift))
        {
            e.Handled = true;
            if (_vm.SendCommand.CanExecute(null)) _vm.SendCommand.Execute(null);
        }
        else if (e.Key == Key.Escape)
        {
            e.Handled = true;
            _host.Platform.Desktop.RestoreForegroundWindow();
        }
    }

    /// <summary>
    /// Files come first, because Explorer adds nothing else of use. Then text, because Excel and Word add a picture of it. A picture is
    /// what is left of a screenshot or of an image from a web page.
    /// </summary>
    internal async Task PasteAsync(IClipboard? clipboard)
    {
        try
        {
            using var data = clipboard == null ? null : await clipboard.TryGetDataAsync();
            if (data == null || data.Formats.Count == 0)
            {
                _vm.RefusePaste(T("There is nothing to paste."));
                return;
            }
            if (await data.TryGetFilesAsync() is { Length: > 0 } files)
            {
                var paths = files.Select(f => f.TryGetLocalPath()).OfType<string>().Where(p => p.Length > 0).ToList();
                if (paths.Count > 0) await _vm.AttachFilesAsync(paths);
                if (paths.Count < files.Length) _vm.RefusePaste(T("Some of the copied items are not files on this PC, so they were not attached. Save them to a folder and copy them from there."));
                return;
            }
            if (await data.TryGetTextAsync() is { } text && !string.IsNullOrWhiteSpace(text))
            {
                text = text.ReplaceLineEndings("\n");
                if (Services.PastedContent.IsLong(text)) await _vm.AttachTextAsync(text);
                else Input.SelectedText = text;
                return;
            }
            if (await data.TryGetBitmapAsync() is { } bitmap)
            {
                using (bitmap)
                    await _vm.AttachPictureAsync(() =>
                    {
                        using var png = new MemoryStream();
                        bitmap.Save(png, new Avalonia.Media.Imaging.PngBitmapEncoderOptions());
                        return png.ToArray();
                    });
                return;
            }
            Log.Info($"Nothing that can be attached on the clipboard: {string.Join(", ", data.Formats.Select(f => f.Identifier))}");
            // Mail programs and archives offer files that exist only inside them.
            var inside = data.Formats.Any(f => f.Identifier.StartsWith("FileGroupDescriptor", StringComparison.OrdinalIgnoreCase));
            _vm.RefusePaste(inside ? T("Some of the copied items are not files on this PC, so they were not attached. Save them to a folder and copy them from there.")
                : T("Skyreach cannot attach what you copied. Copy it as text, a picture or a file instead."));
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            // Another app can hold the clipboard or stop answering for its content.
            Log.Warning($"Could not read the clipboard ({error.GetType().Name}).");
            _vm.RefusePaste(T("Skyreach could not read the clipboard. Copy it again and try once more."));
        }
    }

    private void ScrollReplyToEnd()
    {
        if (!_vm.IsReplyPending) return;
        Dispatcher.UIThread.Post(() =>
        {
            if (!Transcript.IsSelecting) ReplyScroller.ScrollToEnd();
        }, DispatcherPriority.Background);
    }

    private static bool IsAtEnd(ScrollViewer scroller) => scroller.Offset.Y >= scroller.Extent.Height - scroller.Viewport.Height - 24;
    private bool TaskTextAtEnd => IsAtEnd(TaskScroller);

    /// <summary>Progress is read from its end and a result from its start. New progress only moves the view of someone who reads the end.</summary>
    private void ScrollTaskDetails(bool isNew)
    {
        // The new text is not laid out yet, so this is still the place in the old one.
        var atEnd = TaskTextAtEnd;
        if (isNew) TaskTranscript.ClearSelection();
        else if (!atEnd || TaskTranscript.IsSelecting) return;
        var toEnd = !isNew || _vm.TaskIsRunning;
        Dispatcher.UIThread.Post(() =>
        {
            if (toEnd) TaskScroller.ScrollToEnd();
            else TaskScroller.ScrollToHome();
        }, DispatcherPriority.Background);
    }

    private static string KeyLabel(string key) => key.Length > 0 ? key : T("Not set");

    private void UpdateKeycaps()
    {
        TalkKey.Text = KeyLabel(_host.Settings.HotkeyTalk);
        FreeMicKey.Text = KeyLabel(_host.Settings.HotkeyFreeMic);
    }

    // ------------------------------------------------------------------
    // Menus

    private void BuildModelMenu()
    {
        if (ModelMenu is null) return;
        _modelItems.Clear();
        _modelItems.Add(new MenuItem { Header = T("Agent"), IsEnabled = false });
        foreach (var provider in ChatProviders.All)
        {
            var agent = new MenuItem { Header = provider.Name, ToggleType = MenuItemToggleType.Radio, GroupName = "agent", IsChecked = provider.Id == _host.Provider.Id };
            agent.Click += (_, _) => _vm.SelectAgent(provider);
            _modelItems.Add(agent);
        }
        _modelItems.Add(new Separator());
        _modelItems.Add(new MenuItem { Header = T("Model"), IsEnabled = false });
        var state = _vm.ModelState;
        if (state.Models.Count == 0)
        {
            _modelItems.Add(new MenuItem { Header = T(_vm.ModelLoadError.Length > 0 ? _vm.ModelLoadError : "Loading models…"), IsEnabled = false });
            return;
        }
        foreach (var model in state.Models)
        {
            var item = new MenuItem
            {
                Header = model.Badge.Length > 0 ? $"{model.Label}  ·  {model.Badge}" : AgentModelPicker.Title(model),
                IsEnabled = model.Available,
                ToggleType = MenuItemToggleType.Radio,
                GroupName = "model",
                IsChecked = model.Id == state.SelectedModelId,
            };
            if (model.Description.Length > 0) ToolTip.SetTip(item, model.Description);
            if (model.Levels.Count > 0)
            {
                item.Items.Add(new MenuItem { Header = T(state.ThinkingHeader), IsEnabled = false });
                foreach (var level in model.Levels)
                {
                    var levelItem = new MenuItem
                    {
                        Header = level.Label.Length > 0 ? level.Label : level.Id.Length > 0 ? AgentModelPicker.Level(level.Id) : T("Default"),
                        ToggleType = MenuItemToggleType.Radio,
                        IsChecked = model.Id == state.SelectedModelId && level.Id == state.SelectedThinkingId,
                    };
                    if (level.Description.Length > 0) ToolTip.SetTip(levelItem, level.Description);
                    levelItem.Click += (_, _) => _vm.SelectModel(model.Id, level.Id);
                    item.Items.Add(levelItem);
                }
            }
            else item.Click += (_, _) => _vm.SelectModel(model.Id, "");
            _modelItems.Add(item);
        }
    }

    // ------------------------------------------------------------------
    // Geometry

    // The pet has a place on the screen, and the views open beside it, to the side and up or down where there is room. They only move
    // the pet when they fit nowhere, and it is back at its place when they close.

    // The pet fills the width of the window while it is alone, so it does not matter on which side of the panel it would be.
    private const double PetOnlyWidth = 132, PetOnlyHeight = 157;
    // The window with only the pet: its top left corner in screen pixels.
    private PixelPoint _home;
    private PixelPoint _placedAt;
    // The corner of the views' window with the pet: at the bottom left unless one of these is set.
    private bool _petOnRight, _petOnTop;

    private PixelSize InPixels(double width, double height) => new((int)Math.Ceiling(width * DesktopScaling), (int)Math.Ceiling(height * DesktopScaling));
    private PixelSize PetOnlySize => InPixels(PetOnlyWidth, PetOnlyHeight);
    /// <summary>What the view needs. The window can be higher while the pet is dragged.</summary>
    private PixelSize WindowSize => InPixels(Bounds.Width, Root.DesiredSize.Height);
    /// <summary>Where the window with only the pet is, for the window as it is now at a position.</summary>
    private PixelPoint HomeOf(PixelPoint position) =>
        new(position.X + (_petOnRight ? WindowSize.Width - PetOnlySize.Width : 0), position.Y + (_petOnTop ? 0 : WindowSize.Height - PetOnlySize.Height));

    /// <summary>Where the pet is while no view is open.</summary>
    private PixelRect PetHome() => new(new PixelPoint(_home.X, _home.Y + (int)(4 * DesktopScaling)), InPixels(Pet.Width, Pet.Height));

    /// <summary>How high a view beside the pet can get, in pixels.</summary>
    private int HeightFrom(bool top, Avalonia.Platform.Screen screen) => top ? screen.WorkingArea.Bottom - _home.Y : _home.Y + PetOnlySize.Height - screen.WorkingArea.Y;
    /// <summary>And how wide.</summary>
    private int WidthFrom(bool right, Avalonia.Platform.Screen screen) => right ? _home.X + PetOnlySize.Width - screen.Bounds.X : screen.Bounds.Right - _home.X;

    /// <summary>
    /// The views open to the right of the pet until its middle is past three quarters of the screen, and up unless that has too little room for a
    /// conversation. Only call it while no view is open or the pet is dragged: the pet stays where it is, but an open panel jumps to its other side.
    /// </summary>
    private void ChooseSides()
    {
        if (KeepPosition || !_placed || ScreenAt(PetHome().Center) is not { } screen) return;
        var usual = (ViewChrome + 320 + Math.Min(_vm.ListRoom, 300)) * DesktopScaling;
        var past = PetHome().Center.X - (screen.Bounds.X + screen.Bounds.Width * 3 / 4);
        if (!_vm.IsContentVisible)
        {
            var (up, down) = (HeightFrom(false, screen), HeightFrom(true, screen));
            ShowSide(past > 0, top: up < usual && down > up);
            return;
        }
        // An open view jumps only when the pet is well past the limit, not back and forth with a hand that shakes there. And it does so before it
        // has to get narrower, as long as the other side has the room.
        var slack = 30 * DesktopScaling;
        bool Jumps(double here, double there, double needed, bool belongsThere) => here < needed ? there > here + slack : belongsThere && there >= needed + slack;
        ShowSide(
            _petOnRight ^ Jumps(WidthFrom(_petOnRight, screen), WidthFrom(!_petOnRight, screen), _contentWidth * DesktopScaling, _petOnRight ? past < -slack : past > slack),
            _petOnTop ^ Jumps(HeightFrom(_petOnTop, screen), HeightFrom(!_petOnTop, screen), usual, belongsThere: _petOnTop));
    }

    /// <summary>The screen at a point, or the closest one.</summary>
    private Avalonia.Platform.Screen? ScreenAt(PixelPoint point)
    {
        static long Distance(PixelRect rect, PixelPoint p)
        {
            long dx = Math.Max(0, Math.Max(rect.X - p.X, p.X - rect.Right + 1)), dy = Math.Max(0, Math.Max(rect.Y - p.Y, p.Y - rect.Bottom + 1));
            return dx * dx + dy * dy;
        }
        return Screens.All.MinBy(s => Distance(s.Bounds, point)) ?? Screens.Primary;
    }

    /// <summary>The position of a window, moved so that all of the window is on the screen.</summary>
    private static PixelPoint Inside(PixelPoint position, PixelSize size, PixelRect screen) =>
        new(Math.Max(screen.X, Math.Min(position.X, screen.Right - size.Width)), Math.Max(screen.Y, Math.Min(position.Y, screen.Bottom - size.Height)));

    /// <summary>Puts the window where the pet is at its place, all of it on the screen. It grows away from the pet.</summary>
    private void Place(bool pictureFirst = false)
    {
        if (KeepPosition || !_placed || _closed || WindowState == WindowState.Minimized || Bounds.Height <= 0) return;
        if (ScreenAt(PetHome().Center) is not { } screen) return;
        var pet = PetOnlySize;
        _home = Inside(_home, pet, screen.Bounds);
        if (!_vm.IsContentVisible) ChooseSides();
        var size = WindowSize;
        _placedAt = Inside(new(_home.X + (_petOnRight ? pet.Width - size.Width : 0), _home.Y + (_petOnTop ? 0 : pet.Height - size.Height)), size, screen.Bounds);
        if (Position == _placedAt) return;
        if (pictureFirst) _host.Platform.Desktop.DrawNow(Handle);
        Position = _placedAt;
    }

    /// <summary>Something else moved the window, such as Windows with a shortcut.</summary>
    private void FollowPosition()
    {
        if (KeepPosition || !_placed || _move != null || Position == _placedAt || WindowState == WindowState.Minimized) return;
        // Windows moves a minimized window first and reports the state after it. Its small title can be on the screen.
        if (_host.Platform.Desktop.IsMinimized(Handle)) return;
        var rect = new PixelRect(Position, WindowSize);
        if (!Screens.All.Any(s => s.Bounds.Intersects(rect))) return;
        _home = HomeOf(Position);
        _placedAt = Position;
    }

    /// <summary>How wide the view can get beside the pet, but at least what it is now.</summary>
    private double WidestView(double now)
    {
        if (KeepPosition || ScreenAt(PetHome().Center) is not { } screen) return MaxWidth;
        return Math.Clamp(Math.Max(WidthFrom(_petOnRight, screen) / DesktopScaling, now), MinWidth, MaxWidth);
    }

    /// <summary>The corner of the pet, with the panel beside it and the grips on the edges away from it. The pet's place on the screen does not change.</summary>
    internal void ShowSide(bool right, bool top, bool always = false)
    {
        if (!always && (right, top) == (_petOnRight, _petOnTop)) return;
        (_petOnRight, _petOnTop) = (right, top);
        var (outer, edge) = (right ? Avalonia.Layout.HorizontalAlignment.Left : Avalonia.Layout.HorizontalAlignment.Right, top ? Avalonia.Layout.VerticalAlignment.Bottom : Avalonia.Layout.VerticalAlignment.Top);
        Root.ColumnDefinitions = new ColumnDefinitions(right ? "*,Auto" : "Auto,*");
        Root.Margin = right ? new Thickness(14, 4, 0, 16) : new Thickness(0, 4, 14, 16);
        Grid.SetColumn(Pet, right ? 1 : 0);
        Pet.VerticalAlignment = top ? Avalonia.Layout.VerticalAlignment.Top : Avalonia.Layout.VerticalAlignment.Bottom;
        Pet.Margin = right ? new Thickness(-16, 0, 0, -6) : new Thickness(0, 0, -16, -6);
        Grid.SetColumn(PetToast, right ? 1 : 0);
        PetToast.VerticalAlignment = top ? Avalonia.Layout.VerticalAlignment.Top : Avalonia.Layout.VerticalAlignment.Bottom;
        PetToast.Margin = (right, top) switch
        {
            (false, false) => new Thickness(0, 0, -16, 124),
            (true, false) => new Thickness(-16, 0, 0, 124),
            (false, true) => new Thickness(0, 124, -16, 0),
            (true, true) => new Thickness(-16, 124, 0, 0),
        };
        foreach (var part in new Control[] { Panel, TopGrip, CornerGrip, ResizeGrip }) Grid.SetColumn(part, right ? 0 : 1);
        Panel.Classes.Set("petOnRight", right);
        CornerGrip.HorizontalAlignment = ResizeGrip.HorizontalAlignment = outer;
        TopGrip.VerticalAlignment = CornerGrip.VerticalAlignment = edge;
        TopGrip.Margin = top ? new Thickness(24, 0, 24, -4) : new Thickness(24, 4, 24, 0);
        CornerGrip.Margin = new Thickness(right ? -4 : 0, top ? 0 : 4, right ? 0 : -4, top ? -4 : 0);
        ResizeGrip.Margin = new Thickness(right ? -4 : 0, top ? 20 : 30, right ? 0 : -4, 20);
        CornerGrip.Cursor = new Cursor((right, top) switch
        {
            (false, false) => StandardCursorType.TopRightCorner,
            (true, false) => StandardCursorType.TopLeftCorner,
            (false, true) => StandardCursorType.BottomRightCorner,
            _ => StandardCursorType.BottomLeftCorner
        });
    }

    private void RestoreGeometry()
    {
        if (_host.Settings.WindowGeometry is [var x, var y, var width, var height])
        {
            Width = Math.Clamp(width / DesktopScaling, MinWidth, MaxWidth);
            _home = new(x, y + height - PetOnlySize.Height);
            // A version before the sides were automatic saved the window of a pet at its right end.
            if (_host.Settings.PetWasOnRight) _home = new(x + width - PetOnlySize.Width, _home.Y);
            _host.Settings.PetWasOnRight = false;
        }
        else
        {
            if (Screens.Primary is not { } screen) return;
            // First run: bottom centre of the primary screen, above the taskbar.
            var area = screen.WorkingArea;
            _home = new(area.X + (area.Width - (int)(Width * screen.Scaling)) / 2, area.Bottom - (int)(40 * screen.Scaling) - PetOnlySize.Height);
        }
        ChooseSides();
        // The old setting for the side is gone from the file with the next save, so the place has to be in it too.
        _geometryTimer.Start();
        UpdateLayout();
        Place();
    }

    private static readonly string[] DynamicThemeKeys =
    [
        "TextBrush", "MutedTextBrush", "FaintTextBrush",
        "AccentBrush", "OverlayAccentBrush", "AccentDeepBrush", "AccentHoverBrush", "AccentSoftBrush", "AccentSoftHoverBrush", "InkBrush",
        "SurfaceBrush", "SurfaceHoverBrush", "FieldBrush", "PanelBorderBrush",
        "TextControlForeground", "TextControlForegroundFocused", "TextControlForegroundPointerOver",
        "TextControlPlaceholderForeground", "TextControlPlaceholderForegroundFocused", "TextControlPlaceholderForegroundPointerOver",
    ];

    private void ApplyPetTheme()
    {
        var path = string.IsNullOrWhiteSpace(_vm.PetPath) ? PetCatalog.DefaultPetDirectory : _vm.PetPath;
        var theme = PetCatalog.Load(path)?.Theme;

        void RefreshReplies()
        {
            foreach (var rv in this.GetVisualDescendants().OfType<Controls.ReplyView>())
                rv.RefreshTheme();
        }

        if (theme is null)
        {
            ClearValue(RequestedThemeVariantProperty);
            ClearValue(FontFamilyProperty);
            FontSize = 14;
            Controls.ReplyView.ChineseFont = Controls.ReplyView.DefaultChineseFont;

            Panel.ClearValue(Border.BackgroundProperty);
            Panel.ClearValue(Border.BorderBrushProperty);
            Panel.ClearValue(Border.BorderThicknessProperty);
            Panel.ClearValue(Border.CornerRadiusProperty);
            Panel.ClearValue(Border.BoxShadowProperty);
            Composer.ClearValue(Border.BackgroundProperty);
            Composer.ClearValue(Border.BorderBrushProperty);

            foreach (var key in DynamicThemeKeys) Resources.Remove(key);

            Resources["UserBubbleBrush"] = new SolidColorBrush(Color.Parse("#3D5F8FD9"));
            Resources["UserBubbleBorderBrush"] = Brushes.Transparent;
            Resources["UserBubbleBorderThickness"] = new Thickness(0);
            Resources["UserBubbleTextBrush"] = new SolidColorBrush(Color.Parse("#F2F5FF"));
            Resources["UserBubbleCornerRadius"] = new CornerRadius(14, 14, 4, 14);
            Resources["ReplyBubbleBrush"] = Brushes.Transparent;
            Resources["ReplyBubbleBorderBrush"] = Brushes.Transparent;
            Resources["ReplyBubbleBorderThickness"] = new Thickness(0);
            Resources["ReplyBubbleCornerRadius"] = new CornerRadius(0);
            Resources["ReplyBubblePadding"] = new Thickness(0);
            Resources["CardSurfaceBrush"] = new SolidColorBrush(Color.Parse("#14FFFFFF"));
            Resources["CardSubtleBrush"] = new SolidColorBrush(Color.Parse("#0AFFFFFF"));
            Resources["CardHeaderBrush"] = new SolidColorBrush(Color.Parse("#0FFFFFFF"));
            Resources["CardHoverBrush"] = new SolidColorBrush(Color.Parse("#1AFFFFFF"));
            Resources["CardPressedBrush"] = new SolidColorBrush(Color.Parse("#0DFFFFFF"));
            Resources["KeycapBackgroundBrush"] = new SolidColorBrush(Color.Parse("#26FFFFFF"));
            Resources["KeycapBorderBrush"] = new SolidColorBrush(Color.Parse("#40FFFFFF"));
            Resources["AccentTintBrush"] = new SolidColorBrush(Color.Parse("#1F4CC9F0"));
            Resources["AccentTintStrongBrush"] = new SolidColorBrush(Color.Parse("#404CC9F0"));
            Resources["AccentBorderBrush"] = new SolidColorBrush(Color.Parse("#994CC9F0"));
            Resources["AccentNoticeBrush"] = new SolidColorBrush(Color.Parse("#194CC9F0"));
            Resources["AccentDraftBrush"] = new SolidColorBrush(Color.Parse("#334CC9F0"));
            Resources["AccentDraftHoverBrush"] = new SolidColorBrush(Color.Parse("#4D4CC9F0"));
            Resources["AccentDraftBorderBrush"] = new SolidColorBrush(Color.Parse("#804CC9F0"));
            Resources["ProgressTrackBrush"] = new SolidColorBrush(Color.Parse("#1AFFFFFF"));
            Resources["MenuSeparatorBrush"] = new SolidColorBrush(Color.Parse("#265A78B4"));
            Resources["UsagePopupBackground"] = new LinearGradientBrush
            {
                StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
                EndPoint = new RelativePoint(0, 1, RelativeUnit.Relative),
                GradientStops = { new GradientStop(Color.Parse("#D2111C42"), 0), new GradientStop(Color.Parse("#D2070E26"), 1) }
            };
            Resources["UsagePopupBorderBrush"] = new SolidColorBrush(Color.Parse("#665A78B4"));
            Resources["UsagePopupShadow"] = BoxShadows.Parse("0 10 28 0 #99000000");
            Resources["UsageDividerBrush"] = new SolidColorBrush(Color.Parse("#385A78B4"));
            Resources["UsageMeterTrackBrush"] = new SolidColorBrush(Color.Parse("#3B93A3C8"));
            Resources["UsageTakeOverBackground"] = new SolidColorBrush(Color.Parse("#2B4CC9F0"));
            Resources["UsageTakeOverHoverBackground"] = new SolidColorBrush(Color.Parse("#4CC9F0"));
            Resources["UsageTakeOverBorderBrush"] = new SolidColorBrush(Color.Parse("#664CC9F0"));
            Resources["UsageTakeOverForeground"] = new SolidColorBrush(Color.Parse("#E6F7FF"));
            Resources["UsageTakeOverHoverForeground"] = new SolidColorBrush(Color.Parse("#050A1C"));
            Resources["ReplyCodeBackgroundBrush"] = new SolidColorBrush(Color.Parse("#B3050A1C"));
            Resources["ReplyInlineCodeBackgroundBrush"] = new SolidColorBrush(Color.Parse("#33466CB4"));
            Resources["ReplyRuleBrush"] = new SolidColorBrush(Color.Parse("#335A78B4"));
            Resources["ReplyQuoteBrush"] = new SolidColorBrush(Color.Parse("#93A3C8"));
            Resources["MenuFlyoutPresenterBackground"] = new LinearGradientBrush
            {
                StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
                EndPoint = new RelativePoint(0, 1, RelativeUnit.Relative),
                GradientStops = { new GradientStop(Color.Parse("#D4111C42"), 0), new GradientStop(Color.Parse("#D4070E26"), 1) }
            };
            Resources["MenuFlyoutPresenterBorderBrush"] = new SolidColorBrush(Color.Parse("#405A78B4"));
            Resources["MenuFlyoutItemBackgroundPointerOver"] = new SolidColorBrush(Color.Parse("#33466CB4"));
            Resources["MenuFlyoutItemBackgroundPressed"] = new SolidColorBrush(Color.Parse("#4D466CB4"));
            Resources["MenuFlyoutItemForeground"] = new SolidColorBrush(Color.Parse("#F2F5FF"));
            Resources["MenuFlyoutItemForegroundPointerOver"] = Brushes.White;
            Resources["MenuFlyoutItemForegroundPressed"] = Brushes.White;
            Resources["MenuFlyoutItemForegroundDisabled"] = new SolidColorBrush(Color.Parse("#7F93A3C8"));
            Resources["MenuFlyoutSubItemChevronForeground"] = new SolidColorBrush(Color.Parse("#93A3C8"));
            Resources["MenuFlyoutSubItemChevronForegroundPointerOver"] = new SolidColorBrush(Color.Parse("#F2F5FF"));
            Resources["MenuFlyoutSubItemChevronForegroundSubMenuOpened"] = new SolidColorBrush(Color.Parse("#4CC9F0"));
            Resources["OverlaySubtitleFontSize"] = OverlayViewModel.SubtitleFontSize;
            Resources["OverlaySubtitleLineHeight"] = OverlayViewModel.SubtitleLineHeight;
            Resources["OverlaySubtitleMaxHeight"] = OverlayViewModel.SubtitleRows * OverlayViewModel.SubtitleLineHeight + 2;
            Resources["OverlaySmallNoticeFontSize"] = 15.0;
            Resources["UserBubbleLineHeight"] = 21.0;
            Resources["OverlayBodyFontSize"] = 14.0;
            RefreshReplies();
            return;
        }

        static Color WithAlpha(Color c, byte a) => Color.FromArgb(a, c.R, c.G, c.B);
        static Color Mix(Color a, Color b, double t) => Color.FromArgb(
            (byte)Math.Clamp(Math.Round(a.A + (b.A - a.A) * t), 0, 255),
            (byte)Math.Clamp(Math.Round(a.R + (b.R - a.R) * t), 0, 255),
            (byte)Math.Clamp(Math.Round(a.G + (b.G - a.G) * t), 0, 255),
            (byte)Math.Clamp(Math.Round(a.B + (b.B - a.B) * t), 0, 255));

        var isLight = theme.IsLight == true;
        RequestedThemeVariant = isLight ? ThemeVariant.Light : ThemeVariant.Dark;

        if (!string.IsNullOrWhiteSpace(theme.FontFamily))
        {
            var font = new FontFamily(theme.FontFamily);
            FontFamily = font;
            Controls.ReplyView.ChineseFont = font;
        }
        else
        {
            ClearValue(FontFamilyProperty);
            Controls.ReplyView.ChineseFont = Controls.ReplyView.DefaultChineseFont;
        }
        FontSize = theme.FontSize is >= 10 and <= 20 ? theme.FontSize.Value : 14;
        Resources["OverlayBodyFontSize"] = FontSize;
        var subSize = theme.SubtitleFontSize is >= 10 and <= 24 ? theme.SubtitleFontSize.Value : OverlayViewModel.SubtitleFontSize;
        var subLine = Math.Round(subSize * 1.5);
        Resources["OverlaySubtitleFontSize"] = subSize;
        Resources["OverlaySubtitleLineHeight"] = subLine;
        Resources["OverlaySubtitleMaxHeight"] = OverlayViewModel.SubtitleRows * subLine + 2;
        Resources["OverlaySmallNoticeFontSize"] = Math.Max(11.0, Math.Round(subSize * 0.85));
        Resources["UserBubbleLineHeight"] = Math.Round(FontSize * 1.52);

        var panelTop = Color.TryParse(theme.PanelTop, out var pt) ? pt : Color.Parse(isLight ? "#E4F4F8FF" : "#F2111C42");
        var panelBot = Color.TryParse(theme.PanelBottom, out var pb) ? pb : Color.Parse(isLight ? "#E4F2EEFF" : "#F2070E26");
        Panel.Background = new LinearGradientBrush
        {
            StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
            EndPoint = new RelativePoint(0, 1, RelativeUnit.Relative),
            GradientStops = { new GradientStop(panelTop, 0), new GradientStop(panelBot, 1) }
        };

        var borderTop = Color.TryParse(theme.PanelBorderTop, out var bt) ? bt : Color.Parse(isLight ? "#CC88C8FF" : "#405A78B4");
        if (Color.TryParse(theme.PanelBorderBottom, out var bb))
        {
            Panel.BorderBrush = new LinearGradientBrush
            {
                StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
                EndPoint = new RelativePoint(1, 1, RelativeUnit.Relative),
                GradientStops = { new GradientStop(borderTop, 0), new GradientStop(bb, 1) }
            };
        }
        else
        {
            Panel.BorderBrush = new SolidColorBrush(borderTop);
        }

        if (theme.PanelBorderThickness is > 0 and <= 6)
            Panel.BorderThickness = new Thickness(theme.PanelBorderThickness.Value);
        if (theme.PanelCornerRadius is >= 4 and <= 32)
            Panel.CornerRadius = new CornerRadius(theme.PanelCornerRadius.Value);
        if (!string.IsNullOrWhiteSpace(theme.PanelShadow))
        {
            try { Panel.BoxShadow = BoxShadows.Parse(theme.PanelShadow); }
            catch { /* ignore invalid shadow string */ }
        }

        var text = Color.TryParse(theme.TextColor, out var tc) ? tc : Color.Parse(isLight ? "#1B2642" : "#F2F5FF");
        var muted = Color.TryParse(theme.MutedTextColor, out var mc) ? mc : Color.Parse(isLight ? "#55688A" : "#93A3C8");
        var faint = Color.TryParse(theme.FaintTextColor, out var fc) ? fc : Color.Parse(isLight ? "#7D8FAD" : "#5E6E96");
        var accent = Color.TryParse(theme.Accent, out var ac) ? ac : Color.Parse(isLight ? "#2E8BE6" : "#4CC9F0");
        var accentDeep = Color.TryParse(theme.AccentDeep, out var ad) ? ad : Mix(accent, isLight ? Colors.Black : Colors.Black, 0.25);
        var accentFg = Color.TryParse(theme.AccentForeground, out var af) ? af : (isLight ? Colors.White : Color.Parse("#050A1C"));
        var surface = Color.TryParse(theme.Surface, out var sc) ? sc : (isLight ? WithAlpha(accent, 0x22) : Color.Parse("#1A2B4370"));
        var surfaceHover = Color.TryParse(theme.SurfaceHover, out var sh) ? sh : (isLight ? WithAlpha(accent, 0x3A) : Color.Parse("#33466CB4"));

        var textBrush = new SolidColorBrush(text);
        var mutedBrush = new SolidColorBrush(muted);
        var accentBrush = new SolidColorBrush(accent);
        Resources["TextBrush"] = textBrush;
        Resources["MutedTextBrush"] = mutedBrush;
        Resources["FaintTextBrush"] = new SolidColorBrush(faint);
        Resources["AccentBrush"] = accentBrush;
        Resources["OverlayAccentBrush"] = accentBrush;
        Resources["AccentDeepBrush"] = new SolidColorBrush(accentDeep);
        Resources["AccentHoverBrush"] = new SolidColorBrush(Mix(accent, isLight ? Colors.White : Colors.White, 0.2));
        Resources["AccentSoftBrush"] = new SolidColorBrush(WithAlpha(accent, isLight ? (byte)0x26 : (byte)0x33));
        Resources["AccentSoftHoverBrush"] = new SolidColorBrush(WithAlpha(accent, isLight ? (byte)0x3C : (byte)0x47));
        Resources["InkBrush"] = new SolidColorBrush(accentFg);
        Resources["SurfaceBrush"] = new SolidColorBrush(surface);
        Resources["SurfaceHoverBrush"] = new SolidColorBrush(surfaceHover);
        Resources["PanelBorderBrush"] = new SolidColorBrush(WithAlpha(borderTop, isLight ? (byte)0x80 : (byte)0x4D));

        Resources["TextControlForeground"] = textBrush;
        Resources["TextControlForegroundFocused"] = textBrush;
        Resources["TextControlForegroundPointerOver"] = textBrush;
        Resources["TextControlPlaceholderForeground"] = mutedBrush;
        Resources["TextControlPlaceholderForegroundFocused"] = mutedBrush;
        Resources["TextControlPlaceholderForegroundPointerOver"] = mutedBrush;

        Resources["AccentTintBrush"] = new SolidColorBrush(WithAlpha(accent, isLight ? (byte)0x22 : (byte)0x1F));
        Resources["AccentTintStrongBrush"] = new SolidColorBrush(WithAlpha(accent, isLight ? (byte)0x3B : (byte)0x40));
        Resources["AccentBorderBrush"] = new SolidColorBrush(WithAlpha(accent, 0x8C));
        Resources["AccentNoticeBrush"] = new SolidColorBrush(WithAlpha(accent, 0x1D));
        Resources["AccentDraftBrush"] = new SolidColorBrush(WithAlpha(accent, 0x2B));
        Resources["AccentDraftHoverBrush"] = new SolidColorBrush(WithAlpha(accent, 0x45));
        Resources["AccentDraftBorderBrush"] = new SolidColorBrush(WithAlpha(accent, 0x80));

        Resources["CardSurfaceBrush"] = new SolidColorBrush(Color.Parse(isLight ? "#ADFFFFFF" : "#14FFFFFF"));
        Resources["CardSubtleBrush"] = new SolidColorBrush(Color.Parse(isLight ? "#6EFFFFFF" : "#0AFFFFFF"));
        Resources["CardHeaderBrush"] = new SolidColorBrush(Color.Parse(isLight ? "#8CFFFFFF" : "#0FFFFFFF"));
        Resources["CardHoverBrush"] = new SolidColorBrush(Color.Parse(isLight ? "#D8FFFFFF" : "#1AFFFFFF"));
        Resources["CardPressedBrush"] = new SolidColorBrush(Color.Parse(isLight ? "#99FFFFFF" : "#0DFFFFFF"));
        Resources["KeycapBackgroundBrush"] = new SolidColorBrush(Color.Parse(isLight ? "#C8FFFFFF" : "#26FFFFFF"));
        Resources["KeycapBorderBrush"] = new SolidColorBrush(WithAlpha(muted, 0x55));
        Resources["ProgressTrackBrush"] = new SolidColorBrush(WithAlpha(muted, 0x33));

        // User chat bubble
        var userBubble = Color.TryParse(theme.UserBubble, out var ub) ? ub : (isLight ? WithAlpha(accent, 0x33) : Color.Parse("#3D5F8FD9"));
        Resources["UserBubbleBrush"] = new SolidColorBrush(userBubble);
        if (Color.TryParse(theme.UserBubbleBorder, out var ubb))
        {
            Resources["UserBubbleBorderBrush"] = new SolidColorBrush(ubb);
            Resources["UserBubbleBorderThickness"] = new Thickness(1);
        }
        else
        {
            Resources["UserBubbleBorderBrush"] = Brushes.Transparent;
            Resources["UserBubbleBorderThickness"] = new Thickness(0);
        }
        Resources["UserBubbleTextBrush"] = Color.TryParse(theme.UserBubbleText, out var ubt) ? new SolidColorBrush(ubt) : textBrush;
        if (!string.IsNullOrWhiteSpace(theme.UserBubbleRadius))
        {
            try { Resources["UserBubbleCornerRadius"] = CornerRadius.Parse(theme.UserBubbleRadius); }
            catch { Resources["UserBubbleCornerRadius"] = new CornerRadius(14, 14, 4, 14); }
        }
        else Resources["UserBubbleCornerRadius"] = new CornerRadius(14, 14, 4, 14);

        // Assistant reply bubble
        if (Color.TryParse(theme.ReplyBubble, out var rb))
        {
            Resources["ReplyBubbleBrush"] = new SolidColorBrush(rb);
            if (Color.TryParse(theme.ReplyBubbleBorder, out var rbb))
            {
                Resources["ReplyBubbleBorderBrush"] = new SolidColorBrush(rbb);
                Resources["ReplyBubbleBorderThickness"] = new Thickness(1);
            }
            else
            {
                Resources["ReplyBubbleBorderBrush"] = Brushes.Transparent;
                Resources["ReplyBubbleBorderThickness"] = new Thickness(0);
            }
            CornerRadius rRadius = new(16, 16, 16, 4);
            if (!string.IsNullOrWhiteSpace(theme.ReplyBubbleRadius))
            {
                try { rRadius = CornerRadius.Parse(theme.ReplyBubbleRadius); } catch { }
            }
            Thickness rPad = new(14, 10);
            if (!string.IsNullOrWhiteSpace(theme.ReplyBubblePadding))
            {
                try { rPad = Thickness.Parse(theme.ReplyBubblePadding); } catch { }
            }
            Resources["ReplyBubbleCornerRadius"] = rRadius;
            Resources["ReplyBubblePadding"] = rPad;
        }
        else
        {
            Resources["ReplyBubbleBrush"] = Brushes.Transparent;
            Resources["ReplyBubbleBorderBrush"] = Brushes.Transparent;
            Resources["ReplyBubbleBorderThickness"] = new Thickness(0);
            Resources["ReplyBubbleCornerRadius"] = new CornerRadius(0);
            Resources["ReplyBubblePadding"] = new Thickness(0);
        }

        // Composer
        if (Color.TryParse(theme.ComposerBackground, out var compBg))
        {
            Composer.Background = new SolidColorBrush(compBg);
            Resources["FieldBrush"] = new SolidColorBrush(compBg);
        }
        else Composer.ClearValue(Border.BackgroundProperty);
        if (Color.TryParse(theme.ComposerBorder, out var compBorder))
            Composer.BorderBrush = new SolidColorBrush(compBorder);
        else Composer.ClearValue(Border.BorderBrushProperty);

        // Markdown / ReplyView colors
        Resources["ReplyCodeBackgroundBrush"] = new SolidColorBrush(Color.TryParse(theme.CodeBackground, out var cb) ? cb : Color.Parse(isLight ? "#C8E6EEF8" : "#B3050A1C"));
        Resources["ReplyInlineCodeBackgroundBrush"] = new SolidColorBrush(Color.TryParse(theme.InlineCodeBackground, out var icb) ? icb : WithAlpha(accent, isLight ? (byte)0x28 : (byte)0x33));
        Resources["ReplyRuleBrush"] = new SolidColorBrush(Color.TryParse(theme.RuleColor, out var rc) ? rc : WithAlpha(muted, 0x44));
        Resources["ReplyQuoteBrush"] = new SolidColorBrush(Color.TryParse(theme.QuoteColor, out var qc) ? qc : muted);

        // Dropdown / Flyout menu matching the panel
        Resources["MenuFlyoutPresenterBackground"] = new LinearGradientBrush
        {
            StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
            EndPoint = new RelativePoint(0, 1, RelativeUnit.Relative),
            GradientStops = { new GradientStop(WithAlpha(panelTop, 0xD4), 0), new GradientStop(WithAlpha(panelBot, 0xD4), 1) }
        };
        Resources["MenuFlyoutPresenterBorderBrush"] = new SolidColorBrush(WithAlpha(borderTop, 0x99));
        Resources["MenuFlyoutItemBackgroundPointerOver"] = new SolidColorBrush(surfaceHover);
        Resources["MenuFlyoutItemBackgroundPressed"] = new SolidColorBrush(WithAlpha(accent, 0x4D));
        Resources["MenuFlyoutItemForeground"] = textBrush;
        Resources["MenuFlyoutItemForegroundPointerOver"] = textBrush;
        Resources["MenuFlyoutItemForegroundPressed"] = textBrush;
        Resources["MenuFlyoutItemForegroundDisabled"] = new SolidColorBrush(WithAlpha(muted, 0x99));
        Resources["MenuFlyoutSubItemChevronForeground"] = mutedBrush;
        Resources["MenuFlyoutSubItemChevronForegroundPointerOver"] = textBrush;
        Resources["MenuFlyoutSubItemChevronForegroundSubMenuOpened"] = accentBrush;
        Resources["MenuSeparatorBrush"] = new SolidColorBrush(WithAlpha(muted, 0x38));

        // Usage / Limits popup matching the pet theme with balanced translucency & legible contrast
        Resources["UsagePopupBackground"] = new LinearGradientBrush
        {
            StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
            EndPoint = new RelativePoint(0, 1, RelativeUnit.Relative),
            GradientStops = { new GradientStop(WithAlpha(panelTop, 0xD2), 0), new GradientStop(WithAlpha(panelBot, 0xD2), 1) }
        };
        Resources["UsagePopupBorderBrush"] = Color.TryParse(theme.PanelBorderBottom, out var usageBorderBot)
            ? new LinearGradientBrush
            {
                StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
                EndPoint = new RelativePoint(1, 1, RelativeUnit.Relative),
                GradientStops = { new GradientStop(WithAlpha(borderTop, 0xCC), 0), new GradientStop(WithAlpha(usageBorderBot, 0xCC), 1) }
            }
            : new SolidColorBrush(WithAlpha(borderTop, 0xBB));
        Resources["UsagePopupShadow"] = BoxShadows.Parse(isLight ? "0 10 28 0 #385E9CE0" : "0 10 28 0 #99000000");
        Resources["UsageDividerBrush"] = new SolidColorBrush(WithAlpha(muted, isLight ? (byte)0x38 : (byte)0x40));
        Resources["UsageMeterTrackBrush"] = new SolidColorBrush(WithAlpha(muted, isLight ? (byte)0x2E : (byte)0x3D));
        Resources["UsageTakeOverBackground"] = new SolidColorBrush(WithAlpha(accent, isLight ? (byte)0x22 : (byte)0x2B));
        Resources["UsageTakeOverHoverBackground"] = accentBrush;
        Resources["UsageTakeOverBorderBrush"] = new SolidColorBrush(WithAlpha(accent, isLight ? (byte)0x7A : (byte)0x66));
        Resources["UsageTakeOverForeground"] = new SolidColorBrush(isLight ? accentDeep : text);
        Resources["UsageTakeOverHoverForeground"] = new SolidColorBrush(accentFg);

        RefreshReplies();
    }

    private void SaveGeometry()
    {
        if (_host is null || !IsVisible || KeepPosition || !_placed || WindowState == WindowState.Minimized) return;
        // The place of the pet, as the lower left corner of a window with the size of the views.
        var (width, height) = (InPixels(ChosenWidth, 0).Width, WindowSize.Height);
        var geometry = new List<int> { _home.X, _home.Y + PetOnlySize.Height - height, width, height };
        if (!geometry.SequenceEqual(_host.Settings.WindowGeometry)) _host.Store.Update(s => s.WindowGeometry = geometry);
    }

    // ------------------------------------------------------------------
    // Interactive pet reactions, head-pat detection, right-click menu & GIF action importer

    private static readonly IReadOnlyDictionary<string, string[]> DefaultInteractionLines = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase)
    {
        ["pet"] = ["嗯…很温暖呢。", "再摸一会儿也可以哦。", "心情变好了呢~"],
        ["doubleclick"] = ["我在呢，随时听你差遣！", "有什么需要帮忙的吗？", "精力满满，随时待命~"],
        ["feed"] = ["谢谢投喂，能量补充满满！", "好喝~继续陪你工作吧！", "收下这份心意啦！"],
        ["hover"] = ["嗨，我一直在这里陪着你。", "随时叫我哦~"],
        ["edge_peek"] = ["探头~ 找我吗？", "我出来啦！"],
        ["done"] = ["搞定啦！", "顺利完成~"],
    };

    private static readonly (string Slot, string Label)[] ImportableActionSlots =
    [
        ("pet", "摸头 (pet)"),
        ("feed", "投喂 (feed)"),
        ("hover", "悬停打招呼 (hover)"),
        ("doubleclick", "双击互动 (doubleclick)"),
        ("drop", "松手落地 (drop)"),
        ("done", "完成庆祝 (done)"),
        ("edge_peek", "贴边探头 (edge_peek)"),
        ("idle", "待机 (idle)"),
        ("running", "思考/执行中 (running)"),
        ("waiting", "听语音 (waiting)"),
        ("review", "朗读中 (review)"),
        ("sleep", "久置打盹 (sleep)"),
    ];

    private void WirePetInteractions()
    {
        PetMenu.ItemsSource = _petMenuItems;
        PetMenu.Opening += (_, _) => BuildPetMenu();
        Pet.ContextFlyout = PetMenu;

        // Head-pat detection: gently rubbing back and forth over the top half of the pet
        Pet.PointerMoved += (_, e) =>
        {
            if (_move != null || e.GetCurrentPoint(Pet).Properties.IsLeftButtonPressed) return;
            var pos = e.GetPosition(Pet);
            if (pos.Y < 0 || pos.Y > Pet.Bounds.Height * 0.58)
            {
                _petStrokeFlips = 0;
                _petStrokeDist = 0;
                _petStrokeDir = 0;
                return;
            }
            var now = DateTime.UtcNow;
            if (now - _petStrokeAt > TimeSpan.FromSeconds(1.2))
            {
                _petStrokeFlips = 0;
                _petStrokeDist = 0;
                _petStrokeDir = 0;
                _petStrokeLastX = pos.X;
                _petStrokeAt = now;
                return;
            }
            var dx = pos.X - _petStrokeLastX;
            if (Math.Abs(dx) < 8) return;
            var dir = dx > 0 ? 1 : -1;
            if (_petStrokeDir != 0 && dir != _petStrokeDir) _petStrokeFlips++;
            _petStrokeDir = dir;
            _petStrokeDist += Math.Abs(dx);
            _petStrokeLastX = pos.X;
            _petStrokeAt = now;

            if (_petStrokeFlips >= 3 && _petStrokeDist >= 48 && now - _lastPetAt >= TimeSpan.FromSeconds(2.2))
            {
                _lastPetAt = now;
                _petStrokeFlips = 0;
                _petStrokeDist = 0;
                TriggerPetInteraction("pet", 2.2, Controls.PetEffect.PetHearts, showToast: true);
            }
        };

        Pet.PointerExited += (_, _) =>
        {
            _petStrokeFlips = 0;
            _petStrokeDist = 0;
            _petStrokeDir = 0;
        };
    }

    private void TriggerPetInteraction(string action, double durationSeconds, Controls.PetEffect effect, bool showToast = true)
    {
        Pet.PlayReaction(action, TimeSpan.FromSeconds(durationSeconds), effect);
        if (!showToast) return;
        var lines = Pet.CurrentPet?.Interactions is { } custom && custom.TryGetValue(action, out var petLines) && petLines.Length > 0
            ? petLines
            : DefaultInteractionLines.TryGetValue(action, out var defLines) ? defLines : null;
        if (lines is { Length: > 0 })
            ShowPetToast(lines[_petRng.Next(lines.Length)], Math.Max(2.2, durationSeconds + 0.5));
    }

    private void ShowPetToast(string text, double seconds = 2.6)
    {
        PetToastText.Text = text;
        PetToast.IsVisible = true;
        _petToastTimer.Stop();
        _petToastTimer.Interval = TimeSpan.FromSeconds(seconds);
        _petToastTimer.Start();
    }

    private void BuildPetMenu()
    {
        _petMenuItems.Clear();

        void AddAction(string header, Action run)
        {
            var item = new MenuItem { Header = header };
            item.Click += (_, _) => run();
            _petMenuItems.Add(item);
        }

        AddAction("摸摸头", () => TriggerPetInteraction("pet", 2.2, Controls.PetEffect.PetHearts, showToast: true));
        AddAction("投喂 · 递一杯热茶", () => TriggerPetInteraction("feed", 2.2, Controls.PetEffect.Sparkles, showToast: true));
        AddAction("打个招呼", () => TriggerPetInteraction("hover", 1.5, Controls.PetEffect.None, showToast: true));
        AddAction("开心跳一下", () => TriggerPetInteraction("doubleclick", 1.6, Controls.PetEffect.Bounce, showToast: true));
        _petMenuItems.Add(new Separator());

        var edgeDock = new MenuItem
        {
            Header = "贴边自动半藏 / 悬停探头",
            ToggleType = MenuItemToggleType.CheckBox,
            IsChecked = _host?.Settings.PetEdgeDock ?? true,
        };
        edgeDock.Click += (_, _) =>
        {
            if (_host == null) return;
            var next = !_host.Settings.PetEdgeDock;
            _host.Store.Update(s => s.PetEdgeDock = next);
            if (!next) Pet.SetEdgeDock(0, tucked: false);
            ShowPetToast(next ? "拖到屏幕左右边缘就会自动探头啦" : "已关闭贴边半藏", 2.4);
        };
        _petMenuItems.Add(edgeDock);
        _petMenuItems.Add(new Separator());

        var importRoot = new MenuItem { Header = "导入 GIF / WebP 动图作为动作" };
        foreach (var (slot, label) in ImportableActionSlots)
        {
            var slotItem = new MenuItem { Header = label };
            slotItem.Click += async (_, _) => await ImportPetActionClipAsync(slot, label);
            importRoot.Items.Add(slotItem);
        }
        _petMenuItems.Add(importRoot);

        AddAction("打开当前桌宠素材文件夹", OpenCurrentPetFolder);
        _petMenuItems.Add(new Separator());
        AddAction("打开设置", () => _vm.OpenSettingsCommand.Execute(null));
    }

    private async Task ImportPetActionClipAsync(string slot, string label)
    {
        try
        {
            var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = $"选择要绑定到「{label}」的 GIF / WebP / PNG 动图",
                AllowMultiple = false,
                FileTypeFilter =
                [
                    new FilePickerFileType("动图与图片 (*.gif, *.webp, *.png, *.apng)") { Patterns = ["*.gif", "*.webp", "*.png", "*.apng"] },
                ],
            });
            var picked = files.FirstOrDefault()?.TryGetLocalPath();
            if (string.IsNullOrWhiteSpace(picked) || !File.Exists(picked)) return;

            var petDir = Pet.CurrentPet?.Directory;
            if (string.IsNullOrWhiteSpace(petDir) || !Directory.Exists(petDir)) return;
            var actionsDir = Path.Combine(petDir, "actions");
            Directory.CreateDirectory(actionsDir);

            // Remove any previous clip bound to the same slot so the new one takes precedence cleanly
            foreach (var old in Directory.GetFiles(actionsDir, $"{slot}.*"))
            {
                try { File.Delete(old); } catch { }
            }

            var ext = Path.GetExtension(picked).ToLowerInvariant();
            if (ext is not (".gif" or ".webp" or ".png" or ".apng")) ext = ".gif";
            var dest = Path.Combine(actionsDir, $"{slot}{ext}");
            File.Copy(picked, dest, overwrite: true);

            Pet.Reload();
            Pet.PlayReaction(slot, TimeSpan.FromSeconds(2.5), Controls.PetEffect.Sparkles);
            ShowPetToast($"已导入「{label}」动图！", 2.8);
        }
        catch (Exception error)
        {
            Log.Warning($"Failed to import pet clip for {slot}: {error.Message}");
            ShowPetToast("导入失败，请确认素材目录可写。", 2.8);
        }
    }

    private void OpenCurrentPetFolder()
    {
        var petDir = Pet.CurrentPet?.Directory;
        if (string.IsNullOrWhiteSpace(petDir) || !Directory.Exists(petDir)) return;
        try
        {
            var actionsDir = Path.Combine(petDir, "actions");
            Directory.CreateDirectory(actionsDir);
            Process.Start(new ProcessStartInfo { FileName = petDir, UseShellExecute = true });
        }
        catch (Exception error)
        {
            Log.Warning($"Could not open pet folder {petDir}: {error.Message}");
        }
    }
}
