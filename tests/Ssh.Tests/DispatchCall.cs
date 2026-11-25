using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;

namespace Ssh.Tests;

/// <summary>
/// Calls an RDP event sink the way the control does: through the dispinterface's
/// <c>IDispatch::Invoke</c>, so the VARIANT marshalling of a <c>ref int</c>
/// parameter is part of the test. Calling the C# method directly would skip it.
/// </summary>
internal static class DispatchCall
{
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int InvokeFn(
        IntPtr self,
        int dispId,
        ref Guid riid,
        int lcid,
        short flags,
        ref DISPPARAMS parameters,
        IntPtr result,
        IntPtr excepInfo,
        IntPtr argErr);

    private const int VariantSize = 24;          // sizeof(VARIANT) on x64
    private const short VtI4 = 3, VtByRefI4 = 0x4003;

    /// <summary>
    /// Invokes <paramref name="dispId"/> on <paramref name="sink"/>'s
    /// <paramref name="iid"/> interface with <paramref name="args"/> (declaration
    /// order, VT_I4) and, when <paramref name="byRef"/> is not null, one more
    /// trailing VT_BYREF|VT_I4 argument initialised to it. Returns the HRESULT;
    /// <paramref name="byRefAfter"/> is the trailing argument's value after the
    /// call.
    /// </summary>
    public static int Invoke(object sink, Guid iid, int dispId, int[] args, int? byRef, out int byRefAfter)
    {
        ArgumentNullException.ThrowIfNull(sink);
        ArgumentNullException.ThrowIfNull(args);

        IntPtr unknown = IntPtr.Zero;
        IntPtr dispatch = IntPtr.Zero;
        IntPtr block = IntPtr.Zero;
        IntPtr cell = IntPtr.Zero;
        try
        {
            unknown = Marshal.GetIUnknownForObject(sink);
            int hr = Marshal.QueryInterface(unknown, in iid, out dispatch);
            if (hr != 0)
            {
                byRefAfter = 0;
                return hr;
            }

            int count = args.Length + (byRef is null ? 0 : 1);
            if (count > 0)
            {
                block = Marshal.AllocHGlobal(count * VariantSize);
                for (int i = 0; i < count * VariantSize; i++)
                {
                    Marshal.WriteByte(block, i, 0);
                }
            }

            // IDispatch takes its arguments in reverse order: rgvarg[0] is the
            // last parameter. The trailing by-ref argument is the last one.
            int slot = 0;
            if (byRef is int initial)
            {
                cell = Marshal.AllocHGlobal(sizeof(int));
                Marshal.WriteInt32(cell, initial);
                IntPtr variant = IntPtr.Add(block, slot++ * VariantSize);
                Marshal.WriteInt16(variant, 0, VtByRefI4);
                Marshal.WriteIntPtr(variant, 8, cell);
            }

            for (int i = args.Length - 1; i >= 0; i--)
            {
                IntPtr variant = IntPtr.Add(block, slot++ * VariantSize);
                Marshal.WriteInt16(variant, 0, VtI4);
                Marshal.WriteInt32(variant, 8, args[i]);
            }

            var parameters = new DISPPARAMS
            {
                rgvarg = block,
                rgdispidNamedArgs = IntPtr.Zero,
                cArgs = count,
                cNamedArgs = 0,
            };

            // QI, AddRef, Release, GetTypeInfoCount, GetTypeInfo, GetIDsOfNames, Invoke.
            IntPtr vtable = Marshal.ReadIntPtr(dispatch);
            var invoke = Marshal.GetDelegateForFunctionPointer<InvokeFn>(Marshal.ReadIntPtr(vtable, 6 * IntPtr.Size));
            Guid none = Guid.Empty;
            hr = invoke(dispatch, dispId, ref none, 0, 1 /* DISPATCH_METHOD */, ref parameters, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
            byRefAfter = cell == IntPtr.Zero ? 0 : Marshal.ReadInt32(cell);
            return hr;
        }
        finally
        {
            if (cell != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(cell);
            }

            if (block != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(block);
            }

            if (dispatch != IntPtr.Zero)
            {
                _ = Marshal.Release(dispatch);
            }

            if (unknown != IntPtr.Zero)
            {
                _ = Marshal.Release(unknown);
            }
        }
    }
}
