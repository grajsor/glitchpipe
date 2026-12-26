using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using Microsoft.Win32;

namespace Ssh.App;

/// <summary>What an RDP tab connects with; the password is handed over and not kept.</summary>
public sealed record RdpConnection(
    string Server,
    int Port,
    string User,
    string Domain,
    string Password,
    RdpSettings Settings,
    RdpFit Size)
{
    /// <summary>
    /// True when the tab read the target's certificate through the jump host
    /// and the stored pin matches: the app did the identity check the control
    /// would do against 127.0.0.1.
    /// </summary>
    public bool CertificateVerified { get; init; }

    /// <summary>
    /// True when the server chose CredSSP for the tab's own probe through the
    /// jump host: the control then takes nothing less from who answers it.
    /// </summary>
    public bool CredSspOnly { get; init; }
}

/*
 The interop values below were checked against C:\Windows\System32\mstscax.dll
 (type library MSTSCLib) on this machine, 2026-11-25:

 - ProgID MsTscAx.MsTscAx -> CurVer MsTscAx.MsTscAx.10 -> CLSID
   {8B918B82-7985-4C24-89DF-C33AD2BBFBCD} (Apartment).
 - IMsTscNonScriptable IID {C1E6743A-41C1-4A74-832A-0DD06C1C7A0E}: the first
   vtable method after IUnknown is put_ClearTextPassword (memid 1, BSTR).
 - IMsTscAxEvents DIID {336D5562-EFA8-482E-8CB3-C5C0FC7A7DB6}: OnConnected = 2,
   OnLoginComplete = 3, OnDisconnected = 4, OnWarning = 11 (deliberately not
   declared), OnFatalError = 10, OnAutoReconnecting = 17 (reason, attemptCount,
   in/out continue), OnAutoReconnected = 33. OnAutoReconnecting2 = 34 is unused. Full screen,
   re-read 2026-12-09 (mstscax.dll 10.0.26100.8875): OnEnterFullScreenMode = 5,
   OnLeaveFullScreenMode = 6, OnRequestGoFullScreen = 8,
   OnRequestLeaveFullScreen = 9; IMsRdpClient::FullScreen = 104,
   ContainerHandledFullScreen = 173, HotKeyFullScreen = 114,
   DisplayConnectionBar = 187, PinConnectionBar = 188.
 - The in/out continue argument is AutoReconnectContinueState, an int enum:
   autoReconnectContinueAutomatic = 0, autoReconnectContinueStop = 1,
   autoReconnectContinueManual = 2.
 - IMsRdpClient9 has UpdateSessionDisplaySettings (memid 802, seven parameters);
   IMsRdpClient8 has Reconnect (memid 702, width and height), which returns
   ControlReconnectStatus: 0 = controlReconnectStarted,
   1 = controlReconnectBlocked.
 - Seen against xrdp 0.10.1 (2026-11-25): IMsRdpClient8.Reconnect returns 0
   (controlReconnectStarted) and then the control fires OnDisconnected with
   reason 4360, "Failed to reconnect to your remote session...", with
   AdvancedSettings9.CanAutoReconnect false. RdpView therefore asks
   CanAutoReconnect first and reports the resize as blocked when it is false,
   instead of calling Reconnect and losing a session that was still usable.
 - IMsRdpClientNonScriptable5 IID {4F6996D5-D7B1-412C-B0FF-063718566907}
   (IUnknown): put_AllowPromptingForCredentials is vtable slot 63 and its
   get slot 64, VARIANT_BOOL (checked 2026-11-26). Against Windows 11 with a
   wrong password the default (true) opens Windows' credential prompt.
 - IMsRdpClientNonScriptable IID {2F079C4C-87B2-4AFD-97AB-20CDB43038AE}
   (IUnknown): SendKeys (memid 12) is vtable slot 14, taking numKeys,
   VARIANT_BOOL* keyUp and LONG* keyData (scan code, 0x100 extended), returning
   an HRESULT (checked 2026-12-15 against mstscax.dll 10.0.26100.8875).
 - AdvancedSettings9 is IMsRdpClientAdvancedSettings8: RDPPort = 108,
   RedirectDrives = 191, RedirectPrinters = 192, RedirectSmartCards = 194,
   EnableAutoReconnect = 206, AuthenticationLevel = 212, RedirectClipboard = 213,
   AudioRedirectionMode = 215, EnableCredSspSupport = 17.
   SecuredSettings3 is IMsRdpClientSecuredSettings2: KeyboardHookMode = 4.
 - DesktopScaleFactor/DeviceScaleFactor go through IMsRdpExtendedSettings, IID
   {302D8188-0052-4807-806A-362B628F9AC5}, whose Property put/get is memid 1;
   the property names are "DesktopScaleFactor" and "DeviceScaleFactor".
 - Through a tunnel (Task 9): the type library has no separate certificate/NLA
   target name. IMsRdpExtendedSettings exposes only its generic Property bag
   (no documented server-name key), so the control dials and checks Server.
   With 127.0.0.1 that is a name mismatch; the tab therefore reads and pins the
   certificate itself before the control connects, and only a matching pin
   sets AuthenticationLevel 0 (stage E, PLAN.md 3.13). Everywhere else it
   stays 2 and the user answers the warning.
 - "allowed security protocols" in that bag (documented for Windows 11 24H2 and
   later): "CredSSP" keeps the control from any other. mstscax.dll
   10.0.26100.8875 takes it, and a name it does not know is E_UNEXPECTED
   (checked 2026-12-26).
*/

/// <summary>
/// Windows' Remote Desktop ActiveX control, hosted by WinForms <see cref="AxHost"/>.
/// It knows nothing about tabs: apply the connection, connect, resize.
/// </summary>
public sealed class RdpControl : AxHost
{
    private const string ProgId = "MsTscAx.MsTscAx";
    private const string FallbackClsid = "{8B918B82-7985-4C24-89DF-C33AD2BBFBCD}";
    private static readonly string ControlClsid = ResolveClsid() ?? FallbackClsid;

    private ConnectionPointCookie? _events;
    private bool _connected;

    public RdpControl()
        : base(ControlClsid)
    {
        Events.Connected += () => _connected = true;
        Events.AutoReconnected += () => _connected = true;
        Events.Disconnected += _ => _connected = false;
        Events.FatalError += _ => _connected = false;
        Events.AutoReconnecting += (_, _) => _connected = false;
    }

    /// <summary>Whether the ProgID resolves to a registered CLSID on this machine.</summary>
    public static bool IsAvailable => ResolveClsid() is { Length: > 0 };

    /// <summary>
    /// The system's own mstscax.dll, through the merged HKCR view COM uses.
    /// Null when it is the system file; otherwise the line a tab shows.
    /// </summary>
    public static string? RdpServerProblem() => RdpServerProblem(ReadInprocServer);

    public static string? RdpServerProblem(Func<string, string?> readInprocServer)
    {
        ArgumentNullException.ThrowIfNull(readInprocServer);
        string? clsid = ResolveClsid();
        string? value = clsid is null ? null : readInprocServer(clsid);
        if (string.IsNullOrWhiteSpace(value))
        {
            return NotTheSystems("missing");
        }

        string expanded = Environment.ExpandEnvironmentVariables(value.Trim().Trim('"'));
        string actual;
        try
        {
            actual = Path.GetFullPath(expanded);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return NotTheSystems(value);
        }

        return IsTheSystems(actual) ? null : NotTheSystems(actual);
    }

    private static bool IsTheSystems(string file) => string.Equals(
        file,
        Path.GetFullPath(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "System32", "mstscax.dll")),
        StringComparison.OrdinalIgnoreCase);

    private static string NotTheSystems(string what) => $"the RDP control is not the system's ({what}) · not connecting";

    private static string? ReadInprocServer(string clsid)
    {
        using RegistryKey? key = Registry.ClassesRoot.OpenSubKey($@"CLSID\{clsid}\InprocServer32");
        return key?.GetValue(null) as string;
    }

    /// <summary>The HRESULT of the last failed in-place resize, for the status line and tests.</summary>
    public int LastDisplayError { get; private set; }

    /// <summary>
    /// How many times the control retries a lost connection. A short drop came
    /// back on the first attempt in every run against Windows 11; three give up
    /// in about 70 s instead of the control's own 2½ minutes. The test seam
    /// <c>SSH_RDP_RECONNECT_ATTEMPTS</c> (1 or 2) only lowers it.
    /// </summary>
    public static int MaxReconnectAttempts { get; } =
        Environment.GetEnvironmentVariable("SSH_RDP_RECONNECT_ATTEMPTS") switch { "1" => 1, "2" => 2, _ => 3 };

    /// <summary>The control's events; attached to its connection point when the control is created.</summary>
    /// <remarks>Hides <see cref="System.ComponentModel.Component.Events"/>, which this class does not use.</remarks>
    public new RdpEvents Events { get; } = new();

    /// <summary>Every setting and the password, before <see cref="Connect"/>.</summary>
    public void Apply(RdpConnection connection)
    {
        ArgumentNullException.ThrowIfNull(connection);
        dynamic ocx = Ocx();
        dynamic advanced = ocx.AdvancedSettings9;
        dynamic secured = ocx.SecuredSettings3;
        advanced.ContainerHandledFullScreen = 1;
        advanced.DisplayConnectionBar = false;
        advanced.GrabFocusOnConnect = false; // the tab gives it the keyboard (RdpView.DesktopShown)
        RdpConnectionBar.Watch();

        ocx.Server = connection.Server;
        advanced.RDPPort = connection.Port;
        ocx.UserName = connection.User;
        ocx.Domain = connection.Domain;
        ocx.DesktopWidth = connection.Size.Width;
        ocx.DesktopHeight = connection.Size.Height;

        advanced.RedirectDrives = connection.Settings.Drives;
        advanced.RedirectClipboard = connection.Settings.Clipboard;
        advanced.RedirectPrinters = connection.Settings.Printers;
        advanced.RedirectSmartCards = connection.Settings.SmartCards;
        advanced.AudioRedirectionMode = (int)connection.Settings.Audio;
        // 1 sends Windows' key combinations to the remote; `here` and `fullScreen`
        // keep them here (0), the app's own hook routes them in full screen
        // (PLAN.md 3.13, review F065).
        secured.KeyboardHookMode = connection.Settings.Keys == RdpKeys.Remote ? 1 : 0;

        // The identity check stays on: 2 is "warn me". It is 0 only when the
        // tab itself read and matched the certificate through the jump host,
        // so the control would otherwise warn about its own 127.0.0.1.
        advanced.EnableCredSspSupport = true;
        int level = connection.CertificateVerified ? 0 : 2;
        advanced.AuthenticationLevel = level;
        RdpTrace.Write($"authentication level {level}");
        advanced.EnableAutoReconnect = true;
        advanced.MaxReconnectAttempts = MaxReconnectAttempts;

        // A wrong password ends the tab with the control's message, and the
        // form asks again; Windows' own credential prompt would also hold the
        // app's UI thread while it is open.
        DisallowCredentialPrompts(ocx);

        var extended = (IMsRdpExtendedSettings)ocx;
        Marshal.ThrowExceptionForHR(extended.PutProperty("DesktopScaleFactor", connection.Size.DesktopScale));
        Marshal.ThrowExceptionForHR(extended.PutProperty("DeviceScaleFactor", connection.Size.DeviceScale));

        // It stays for the control's own reconnects. A Windows before 11 24H2
        // refuses the name, and its control goes on offering CredSSP first.
        if (connection.CredSspOnly)
        {
            int held = extended.PutProperty("allowed security protocols", "CredSSP");
            HeldToCredSsp = held >= 0;
            RdpTrace.Write(held >= 0 ? "security protocols CredSSP" : $"security protocols not held 0x{held:X8}");
        }

        // Ctrl+Alt with an arrow raises OnFocusReleased instead of going to the remote desktop, as it
        // did by default before Windows 11 22H2. A control that does not know the name connects without it.
        if (connection.Settings.LeaveKeys)
        {
            int left = extended.PutProperty("AllowAxToContainerEvents", true);
            if (left < 0)
            {
                RdpTrace.Write($"leave-keys refused 0x{left:X8}");
            }
        }

        // In memory only; Apply does not keep the connection or the password.
        ((IMsTscNonScriptable)ocx).ClearTextPassword = connection.Password;
    }

    /// <summary>True when the control takes no other protocol than CredSSP (<see cref="RdpConnection.CredSspOnly"/>, on a Windows that knows it).</summary>
    public bool HeldToCredSsp { get; private set; }

    public void Connect() => Ocx().Connect();

    public void Disconnect() => Ocx().Disconnect();


    /// <summary>
    /// Whether the control's own auto-reconnect works for this session; false
    /// when the control is not created or cannot answer.
    /// </summary>
    public bool CanAutoReconnect
    {
        get
        {
            try
            {
                dynamic ocx = Ocx();
                return (bool)ocx.AdvancedSettings9.CanAutoReconnect;
            }
            catch (Exception ex) when (ex is COMException or InvalidOperationException or Microsoft.CSharp.RuntimeBinder.RuntimeBinderException)
            {
                return false;
            }
        }
    }

    /// <summary>The extended disconnect reason, or 0 when the control cannot report it.</summary>
    public int ExtendedDisconnectReason
    {
        get
        {
            try
            {
                dynamic ocx = Ocx();
                return ToInt(ocx.ExtendedDisconnectReason);
            }
            catch (Exception ex) when (ex is COMException or InvalidOperationException or Microsoft.CSharp.RuntimeBinder.RuntimeBinderException)
            {
                return 0;
            }
        }
    }

    /// <summary>The control's reported desktop size, or (0,0) when it cannot answer yet.</summary>
    public (int Width, int Height) DesktopSize
    {
        get
        {
            try
            {
                dynamic ocx = Ocx();
                return (ToInt(ocx.DesktopWidth), ToInt(ocx.DesktopHeight));
            }
            catch (Exception ex) when (ex is COMException or InvalidOperationException or Microsoft.CSharp.RuntimeBinder.RuntimeBinderException)
            {
                return (0, 0);
            }
        }
    }

    /// <summary>
    /// Sets the remote resolution on the live session. False means this session
    /// cannot resize in place (no display-control channel): call
    /// <see cref="Reconnect"/> instead.
    /// </summary>
    public bool TryUpdateDisplay(RdpFit fit)
    {
        try
        {
            dynamic ocx = Ocx();
            ocx.UpdateSessionDisplaySettings(
                (uint)fit.Width, (uint)fit.Height, (uint)fit.Width, (uint)fit.Height, 0u, fit.DesktopScale, fit.DeviceScale);
            return true;
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException or Microsoft.CSharp.RuntimeBinder.RuntimeBinderException or InvalidCastException or ArgumentException)
        {
            LastDisplayError = ex is COMException com ? com.HResult : 0;
            return false;
        }
    }

    /// <summary>
    /// The older-server path: reconnect at the new size (the tunnel stays).
    /// True when the control started (controlReconnectStarted); false when it
    /// refused (controlReconnectBlocked) or could not be asked at all: a
    /// server that refuses to reconnect is not the end of the tab, so every
    /// failure is reported as blocked and traced, never thrown.
    /// </summary>
    public bool Reconnect(RdpFit fit)
    {
        try
        {
            dynamic ocx = Ocx();
            return IsReconnectStarted(ocx.Reconnect((uint)fit.Width, (uint)fit.Height));
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException or Microsoft.CSharp.RuntimeBinder.RuntimeBinderException or InvalidCastException)
        {
            RdpTrace.Write($"resize reconnect-error {ex.GetType().Name}");
            return false;
        }
    }

    /// <summary>
    /// Whether a <c>Reconnect</c> status is <c>controlReconnectStarted</c> (0,
    /// an integral number). Anything else - <c>controlReconnectBlocked</c>, no
    /// status, a string, a non-integral number - means the reconnect did not
    /// start.
    /// </summary>
    public static bool IsReconnectStarted(object? status) => status switch
    {
        sbyte value => value == 0,
        byte value => value == 0,
        short value => value == 0,
        ushort value => value == 0,
        int value => value == 0,
        uint value => value == 0,
        long value => value == 0,
        ulong value => value == 0,
        _ => false,
    };

    /// <summary>The control's own words for a disconnect reason.</summary>
    public string DescribeDisconnect(int reason)
    {
        try
        {
            dynamic ocx = Ocx();
            return (string)ocx.GetErrorDescription(reason, ToInt(ocx.ExtendedDisconnectReason));
        }
        catch (Exception ex) when (ex is COMException or InvalidCastException or InvalidOperationException or Microsoft.CSharp.RuntimeBinder.RuntimeBinderException)
        {
            return $"disconnected (reason {reason})";
        }
    }

    /// <summary>
    /// Sends scan-code key events to the remote desktop through the control's
    /// <c>IMsRdpClientNonScriptable.SendKeys</c>; false when the control is
    /// not connected, refuses the call or is not created.
    /// </summary>
    public bool SendKeys(IReadOnlyList<(ushort ScanCode, bool Extended, bool Up)> keys)
    {
        ArgumentNullException.ThrowIfNull(keys);
        if (!_connected || keys.Count == 0)
        {
            return false;
        }

        try
        {
            dynamic ocx = Ocx();
            bool sent = false;
            WithNonScriptable((object)ocx, NonScriptableIid, vtable =>
            {
                short[] keyUp = new short[keys.Count];
                int[] keyData = new int[keys.Count];
                for (int i = 0; i < keys.Count; i++)
                {
                    (ushort scanCode, bool extended, bool up) = keys[i];
                    keyUp[i] = up ? (short)-1 : (short)0;
                    keyData[i] = scanCode | (extended ? 0x100 : 0);
                }

                var send = Marshal.GetDelegateForFunctionPointer<SendKeysFunc>(
                    Marshal.ReadIntPtr(vtable.Table, SendKeysSlot * IntPtr.Size));
                // An unexpected code is a key not sent, never an exception
                // that ends the app (review F064).
                int hr = send(vtable.Self, keys.Count, keyUp, keyData);
                sent = hr >= 0;
            });
            return sent;
        }
        catch (Exception ex) when (ex is COMException or InvalidCastException or InvalidOperationException or Microsoft.CSharp.RuntimeBinder.RuntimeBinderException)
        {
            return false;
        }
    }

    /// <summary>The applied settings as the control has them; for tests and diagnostics.</summary>
    public IReadOnlyDictionary<string, object?> ReadBack()
    {
        dynamic ocx = Ocx();
        dynamic advanced = ocx.AdvancedSettings9;
        dynamic secured = ocx.SecuredSettings3;
        var extended = (IMsRdpExtendedSettings)ocx;
        return new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["Server"] = (string)ocx.Server,
            ["RDPPort"] = ToInt(advanced.RDPPort),
            ["UserName"] = (string)ocx.UserName,
            ["Domain"] = (string)ocx.Domain,
            ["DesktopWidth"] = ToInt(ocx.DesktopWidth),
            ["DesktopHeight"] = ToInt(ocx.DesktopHeight),
            ["RedirectDrives"] = (bool)advanced.RedirectDrives,
            ["RedirectClipboard"] = (bool)advanced.RedirectClipboard,
            ["RedirectPrinters"] = (bool)advanced.RedirectPrinters,
            ["RedirectSmartCards"] = (bool)advanced.RedirectSmartCards,
            ["AudioRedirectionMode"] = ToInt(advanced.AudioRedirectionMode),
            ["KeyboardHookMode"] = ToInt(secured.KeyboardHookMode),
            ["ContainerHandledFullScreen"] = ToInt(advanced.ContainerHandledFullScreen),
            ["DisplayConnectionBar"] = (bool)advanced.DisplayConnectionBar,
            ["EnableCredSspSupport"] = (bool)advanced.EnableCredSspSupport,
            ["AuthenticationLevel"] = ToInt(advanced.AuthenticationLevel),
            ["EnableAutoReconnect"] = (bool)advanced.EnableAutoReconnect,
            ["MaxReconnectAttempts"] = ToInt(advanced.MaxReconnectAttempts),
            ["AllowPromptingForCredentials"] = AllowPromptingForCredentials(ocx),
            ["DesktopScaleFactor"] = ToInt(extended.GetProperty("DesktopScaleFactor")),
            ["DeviceScaleFactor"] = ToInt(extended.GetProperty("DeviceScaleFactor")),
        };
    }

    // IMsRdpClientNonScriptable5 is an IUnknown interface whose two
    // AllowPromptingForCredentials accessors sit at vtable slots 63 and 64,
    // after 60 inherited ones; they are called through the vtable rather than
    // declaring every slot before them. IMsRdpClientNonScriptable's SendKeys
    // is slot 14.
    private static readonly Guid NonScriptable5Iid = new("4F6996D5-D7B1-412C-B0FF-063718566907");
    private static readonly Guid NonScriptableIid = new("2F079C4C-87B2-4AFD-97AB-20CDB43038AE");
    private const int PutAllowPromptingForCredentialsSlot = 63;
    private const int GetAllowPromptingForCredentialsSlot = 64;
    private const int SendKeysSlot = 14;

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int PutVariantBool(IntPtr self, short value);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetVariantBool(IntPtr self, out short value);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int SendKeysFunc(
        IntPtr self,
        int numKeys,
        [MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 1)] short[] keyUp,
        [MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 1)] int[] keyData);

    private static void DisallowCredentialPrompts(object ocx) => WithNonScriptable5(ocx, vtable =>
    {
        var put = Marshal.GetDelegateForFunctionPointer<PutVariantBool>(Marshal.ReadIntPtr(vtable.Table, PutAllowPromptingForCredentialsSlot * IntPtr.Size));
        Marshal.ThrowExceptionForHR(put(vtable.Self, 0)); // VARIANT_FALSE
    });

    /// <summary>Whether the control may open Windows' credential prompt; null when it has no such setting.</summary>
    private static bool? AllowPromptingForCredentials(object ocx)
    {
        bool? allowed = null;
        WithNonScriptable5(ocx, vtable =>
        {
            var get = Marshal.GetDelegateForFunctionPointer<GetVariantBool>(Marshal.ReadIntPtr(vtable.Table, GetAllowPromptingForCredentialsSlot * IntPtr.Size));
            Marshal.ThrowExceptionForHR(get(vtable.Self, out short value));
            allowed = value != 0;
        });
        return allowed;
    }

    private static void WithNonScriptable5(object ocx, Action<(IntPtr Self, IntPtr Table)> call) =>
        WithNonScriptable(ocx, NonScriptable5Iid, call);

    private static void WithNonScriptable(object ocx, Guid iid, Action<(IntPtr Self, IntPtr Table)> call)
    {
        IntPtr unknown = Marshal.GetIUnknownForObject(ocx);
        try
        {
            if (Marshal.QueryInterface(unknown, in iid, out IntPtr self) != 0)
            {
                return;
            }

            try
            {
                call((self, Marshal.ReadIntPtr(self)));
            }
            finally
            {
                _ = Marshal.Release(self);
            }
        }
        finally
        {
            _ = Marshal.Release(unknown);
        }
    }

    protected override void CreateSink()
    {
        base.CreateSink();
        if (GetOcx() is { } ocx)
        {
            _events = new ConnectionPointCookie(ocx, Events, typeof(IMsTscAxEvents));
        }
    }

    protected override void DetachSink()
    {
        _events?.Disconnect();
        _events = null;
        base.DetachSink();
    }

    private object? _systems;

    /// <summary>
    /// The control COM made, once its code was seen to be the system's file's: every call goes through here, so
    /// another program's gets nothing. The registry's path (<see cref="RdpServerProblem()"/>) does not show a class
    /// that is sent on to another one (<c>TreatAs</c>).
    /// </summary>
    private dynamic Ocx()
    {
        object ocx = GetOcx() ?? throw new InvalidOperationException("the RDP control is not created");
        if (!ReferenceEquals(ocx, _systems))
        {
            string? file = FileOfCode(ocx);
            if (file is null || !IsTheSystems(file))
            {
                throw new InvalidOperationException(NotTheSystems(file ?? "its code is in no file"));
            }

            _systems = ocx;
        }

        return ocx;
    }

    /// <summary>The file the object's first function was loaded from; null when it is in none.</summary>
    private static string? FileOfCode(object ocx)
    {
        IntPtr unknown = Marshal.GetIUnknownForObject(ocx);
        try
        {
            IntPtr function = Marshal.ReadIntPtr(Marshal.ReadIntPtr(unknown));
            char[] name = new char[1024];
            int length = GetModuleHandleEx(FromAddress | UnchangedCount, function, out IntPtr module)
                ? GetModuleFileName(module, name, name.Length)
                : 0;
            return length > 0 && length < name.Length ? new string(name, 0, length) : null;
        }
        finally
        {
            _ = Marshal.Release(unknown);
        }
    }

    private const uint UnchangedCount = 2;
    private const uint FromAddress = 4;

    [DllImport("kernel32.dll", EntryPoint = "GetModuleHandleExW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetModuleHandleEx(uint flags, IntPtr address, out IntPtr module);

    [DllImport("kernel32.dll", EntryPoint = "GetModuleFileNameW", CharSet = CharSet.Unicode)]
    private static extern int GetModuleFileName(IntPtr module, [Out] char[] name, int size);

    private static int ToInt(object? value) =>
        value is null ? 0 : Convert.ToInt32(value, CultureInfo.InvariantCulture);

    private static string? ResolveClsid()
    {
        try
        {
            using RegistryKey? current = Registry.ClassesRoot.OpenSubKey($@"{ProgId}\CurVer");
            if (current?.GetValue(null) is not string version || version.Length == 0)
            {
                return null;
            }

            using RegistryKey? clsid = Registry.ClassesRoot.OpenSubKey($@"{version}\CLSID");
            return clsid?.GetValue(null) as string;
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException)
        {
            return null;
        }
    }

    [ComImport]
    [Guid("C1E6743A-41C1-4A74-832A-0DD06C1C7A0E")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMsTscNonScriptable
    {
        string ClearTextPassword { set; }
    }

    [ComImport]
    [Guid("302D8188-0052-4807-806A-362B628F9AC5")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMsRdpExtendedSettings
    {
        [PreserveSig]
        int PutProperty([MarshalAs(UnmanagedType.BStr)] string name, [MarshalAs(UnmanagedType.Struct)] object value);

        [return: MarshalAs(UnmanagedType.Struct)]
        object GetProperty([MarshalAs(UnmanagedType.BStr)] string name);
    }
}
