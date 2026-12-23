using System.Runtime.InteropServices;

// Every native library the app names itself is one of Windows', and comes from
// System32. Without this .NET and Windows look in the exe's own folder first
// for the ones Windows does not pin (iphlpapi, dwmapi, winmm): a file of that
// name planted in Downloads, beside the exe, would run as the user. The one
// library that is not Windows' says so itself (TerminalNative).
[assembly: DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
