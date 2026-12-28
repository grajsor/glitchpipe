using System.Runtime.InteropServices;

// All libraries the app names are Windows' own, loaded from System32. Else those Windows does not pin (iphlpapi,
// dwmapi, winmm) are sought beside the exe first, and a file planted there, say in Downloads, would run as the user.
// The one that is not Windows' says so itself (TerminalNative).
[assembly: DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
