using System.Runtime.InteropServices;

namespace Skilly.Headless;

internal static class NativeConsole
{
    public const int AttachParentProcess = -1;

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool AttachConsole(int processId);
}
