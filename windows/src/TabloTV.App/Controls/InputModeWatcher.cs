using System.Windows;
using System.Windows.Input;

namespace TabloTV.App.Controls;

/// <summary>
/// Tracks whether the user is currently driving the app with a finger or a
/// mouse, so hit targets and timeouts can follow.
///
/// <para>Sizing for touch unconditionally would make the transport bar clumsy
/// with a mouse, and sizing for a mouse makes it unusable with a finger. This
/// watches what actually happened last and lets the UI re-size live.</para>
///
/// <para>The discriminator is <see cref="MouseEventArgs.StylusDevice"/>: WPF
/// promotes every touch to a synthetic mouse event, so a naive mouse handler
/// would immediately flip the mode back. A promoted event carries a non-null
/// StylusDevice; a real mouse does not.</para>
/// </summary>
public static class InputModeWatcher
{
    private static bool _started;

    /// <summary>
    /// True when the most recent input came from touch or a stylus. Drives the
    /// metric set, so it only flips on release — see <see cref="SetDeferred"/>.
    /// </summary>
    public static bool IsTouch { get; private set; }

    /// <summary>
    /// Like <see cref="IsTouch"/> but includes a flip that is still pending.
    ///
    /// <para>For anything reacting to the current gesture rather than to layout:
    /// the on-screen keyboard is raised from GotFocus, which arrives from the
    /// promoted mouse-down — before the release commits the flip — so reading
    /// IsTouch there would miss the very tap that switched into touch mode, and
    /// GotFocus won't fire again while the field keeps focus.</para>
    /// </summary>
    public static bool IsTouchNow => IsTouch || (_pending && _pendingValue);

    public static event Action? Changed;

    public static void Start()
    {
        if (_started)
        {
            return;
        }
        _started = true;

        // Class handlers so this sees input anywhere in the app, including
        // inside LibVLCSharp's overlay window, without every view opting in.
        EventManager.RegisterClassHandler(
            typeof(UIElement),
            UIElement.PreviewTouchDownEvent,
            new EventHandler<TouchEventArgs>((_, _) => SetDeferred(true)));

        EventManager.RegisterClassHandler(
            typeof(UIElement),
            UIElement.PreviewStylusDownEvent,
            new StylusDownEventHandler((_, _) => SetDeferred(true)));

        EventManager.RegisterClassHandler(
            typeof(UIElement),
            UIElement.PreviewMouseDownEvent,
            new MouseButtonEventHandler((_, e) =>
            {
                // A promoted down can arrive at contact time for press-and-drag.
                if (e.StylusDevice is not null)
                {
                    SetDeferred(true);
                }
                else
                {
                    Set(false);
                }
            }));

        // Commit on release. The mouse-up is the safety net for a contact that
        // never delivers a touch-up.
        EventManager.RegisterClassHandler(
            typeof(UIElement),
            UIElement.PreviewTouchUpEvent,
            new EventHandler<TouchEventArgs>((_, _) => Commit()));

        EventManager.RegisterClassHandler(
            typeof(UIElement),
            UIElement.PreviewStylusUpEvent,
            new StylusEventHandler((_, _) => Commit()));

        EventManager.RegisterClassHandler(
            typeof(UIElement),
            UIElement.PreviewMouseUpEvent,
            new MouseButtonEventHandler((_, _) => Commit()));

        EventManager.RegisterClassHandler(
            typeof(UIElement),
            UIElement.PreviewMouseMoveEvent,
            new MouseEventHandler((_, e) =>
            {
                // Only a genuine pointer move flips back to mouse mode. Touch
                // promotion also raises moves, and those carry a StylusDevice.
                if (e.StylusDevice is null)
                {
                    Set(false);
                }
            }));
    }

    private static bool _pending;
    private static bool _pendingValue;

    /// <summary>
    /// Touch flips the mode only once the finger lifts.
    ///
    /// <para>Republishing the metric set re-flows the layout, and doing that
    /// between touch-down and touch-up moves the control out from under the
    /// finger: WPF promotes a tap to mouse input at lift and hit-tests against
    /// the <i>new</i> layout, so the very tap that switched modes landed on the
    /// wrong control — a guide row or two off, or nothing at all. Committing on
    /// the release keeps the promoted click and the re-flow in the right order.</para>
    /// </summary>
    private static void SetDeferred(bool touch)
    {
        _pendingValue = touch;
        _pending = IsTouch != touch;
    }

    private static void Commit()
    {
        if (!_pending)
        {
            return;
        }
        _pending = false;
        Set(_pendingValue);
    }

    private static void Set(bool touch)
    {
        _pending = false;
        if (IsTouch == touch)
        {
            return;
        }
        IsTouch = touch;
        Changed?.Invoke();
    }
}
