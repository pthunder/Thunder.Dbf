//      [data]........................[data]     ProjectThunder :: Thunder.Dbf tests
//             ^ nothing here takes room         A huge file for a test, without the gigabytes.

using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Thunder.Dbf.Tests;

internal static class SparseFile
{
    private const uint SetSparse = 0x000900C4; // FSCTL_SET_SPARSE

    /// <summary>Windows only leaves gaps unallocated in a file marked sparse; Linux and macOS always do.</summary>
    public static void Mark(FileStream file)
    {
        if (OperatingSystem.IsWindows())
            Assert.True(DeviceIoControl(file.SafeFileHandle, SetSparse, IntPtr.Zero, 0, IntPtr.Zero, 0, out _, IntPtr.Zero));
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControl(SafeFileHandle file, uint code, IntPtr input, int inputSize, IntPtr output, int outputSize, out int returned, IntPtr overlapped);
}
