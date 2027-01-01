using static Ssh.App.TabNative;

namespace Ssh.App;

/// <summary>Where a mouse message goes.</summary>
internal enum MouseTarget
{
    App,
    Program,
    Nobody,
}

/// <summary>The rule's decision for one mouse message, with the wheel's turns and the press or capture the view acts on.</summary>
internal readonly record struct MouseTurn(MouseTarget Target, int Turns, bool PressedHere, bool ReleaseCapture);

/// <summary>
/// Whose mouse button it is: the buttons the app and the program hold, the selection gesture and the click count. The
/// view does the acting; this only keeps the state and decides.
/// </summary>
internal sealed class MouseOwner
{
    private int _buttonsDown; // the program saw these go down
    private int _ownButtons; // these went down for the app or the control
    private bool _selectionGesture;

    private int _gestureClicks;
    private int _lastDownTime;
    private IntPtr _lastDownPoint;
    private IntPtr _firstDownPoint;
    private bool _lastGestureWasClick;

    public bool SelectionGesture => _selectionGesture;

    public bool OwnLeft => (_ownButtons & 1) != 0;

    public int ProgramButtons => _buttonsDown;

    public int Clicks => _gestureClicks;

    public IntPtr FirstDownPoint => _firstDownPoint;

    /// <summary>
    /// Shift keeps the mouse from a program, to select, as in xterm. But whoever got a button's press also gets its
    /// release, whatever Shift and the program's modes are by then, and the moves while it is down.
    /// </summary>
    public MouseTurn Decide(int message, int keys, MouseTracking tracking, bool alternateScreen, bool hasShell, bool confirms)
    {
        bool shift = (keys & MkShift) != 0;
        int button = message is >= WmLButtonDown and <= WmMButtonDblClk ? 1 << ButtonOf(message) : 0;
        bool release = message is WmLButtonUp or WmMButtonUp or WmRButtonUp;
        bool pressedHere = release && (_ownButtons & button) != 0;
        // Shift makes the wheel fast (PLAN.md 6). Not in a selection, and not where a program takes the mouse on the
        // normal screen: there Shift scrolls the history.
        int turns = message == WmMouseWheel && shift && (keys & MkControl) == 0 &&
            !_selectionGesture && (_ownButtons & 1) == 0 &&
            (tracking == MouseTracking.None || alternateScreen)
            ? FastWheelTurns
            : 1;
        bool programs = (!shift || turns > 1) && !_selectionGesture && !confirms;
        if (release)
        {
            _ownButtons &= ~button;
            programs = (_buttonsDown & button) != 0;
            if (programs && (tracking == MouseTracking.None || !hasShell))
            {
                // The program stopped taking the mouse meanwhile: the release is nobody's.
                _buttonsDown &= ~button;
                return new MouseTurn(MouseTarget.Nobody, turns, pressedHere, ReleaseCapture: _buttonsDown == 0);
            }
        }
        else if (message == WmMouseMove)
        {
            programs = !_selectionGesture && (_ownButtons & 1) == 0 && (!shift || _buttonsDown != 0);
        }

        if (tracking != MouseTracking.None && hasShell && programs)
        {
            if (button != 0 && !release)
            {
                _ownButtons &= ~button;
            }

            return new MouseTurn(MouseTarget.Program, turns, pressedHere, ReleaseCapture: false);
        }

        if (button != 0 && !release)
        {
            _ownButtons |= button;
            _buttonsDown &= ~button; // an earlier press whose release went elsewhere
        }

        return new MouseTurn(MouseTarget.App, turns, pressedHere, ReleaseCapture: false);
    }

    /// <summary>Another window took the mouse: the selection and the own left button end with the capture.</summary>
    public void CaptureLost()
    {
        _selectionGesture = false;
        _ownButtons &= ~1; // the right one never has the mouse
    }

    public void BeginSelection() => _selectionGesture = true;

    /// <summary>Ends the selection gesture; true if one was open.</summary>
    public bool EndSelection()
    {
        bool was = _selectionGesture;
        _selectionGesture = false;
        return was;
    }

    public int CountClicks(int time, IntPtr point, bool doubleClick, int doubleClickTime, int drift)
    {
        // The press before must have been a click: after a drag that ended where it began, this is no double-click.
        int clicks = doubleClick ||
            (_lastGestureWasClick &&
             unchecked(time - _lastDownTime) <= doubleClickTime &&
             Distance(point, _lastDownPoint) <= drift)
            ? _gestureClicks + 1
            : 1;
        _lastDownTime = time;
        _lastDownPoint = point;
        if (clicks == 1)
        {
            _firstDownPoint = point;
        }

        _gestureClicks = clicks;
        return clicks;
    }

    public void GestureEnded(bool wasClick) => _lastGestureWasClick = wasClick;

    public void ProgramPressed(int button) => _buttonsDown |= 1 << button;

    /// <summary>True when the program holds no button any more and the capture is to be let go.</summary>
    public bool ProgramReleased(int button)
    {
        _buttonsDown &= ~(1 << button);
        return _buttonsDown == 0;
    }

    /// <summary>Takes the program's buttons for the view to report; returns those that were held.</summary>
    public int TakeProgramButtons()
    {
        int buttons = _buttonsDown;
        _buttonsDown = 0;
        return buttons;
    }

    internal static int ButtonOf(int message) => message switch
    {
        WmLButtonDown or WmLButtonUp or WmLButtonDblClk => MouseReport.Left,
        WmMButtonDown or WmMButtonUp or WmMButtonDblClk => MouseReport.Middle,
        _ => MouseReport.Right,
    };

    /// <summary>Pixels across plus pixels down.</summary>
    internal static int Distance(IntPtr a, IntPtr b)
    {
        int ax = (short)((long)a & 0xFFFF), ay = (short)(((long)a >> 16) & 0xFFFF);
        int bx = (short)((long)b & 0xFFFF), by = (short)(((long)b >> 16) & 0xFFFF);
        return Math.Abs(ax - bx) + Math.Abs(ay - by);
    }
}
