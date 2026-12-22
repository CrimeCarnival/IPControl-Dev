using System.Runtime.InteropServices;

namespace IPControl.Agent;

internal static class MacLocalDragCanceller
{
    private const string ApplicationServices = "/System/Library/Frameworks/ApplicationServices.framework/ApplicationServices";
    private const string CoreFoundation = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";
    private const int kCGHIDEventTap = 0;
    private const int kCGEventSourceStateHIDSystemState = 1;
    private const ushort MacEscapeKeyCode = 53;

    [DllImport(ApplicationServices)] private static extern IntPtr CGEventSourceCreate(int stateID);
    [DllImport(ApplicationServices)] private static extern IntPtr CGEventCreateKeyboardEvent(IntPtr source, ushort virtualKey, bool keyDown);
    [DllImport(ApplicationServices)] private static extern void CGEventPost(int tap, IntPtr eventRef);
    [DllImport(CoreFoundation)] private static extern void CFRelease(IntPtr cf);

    public static void CancelDrag()
    {
        if (!OperatingSystem.IsMacOS())
        {
            return;
        }

        try
        {
            IntPtr source = CGEventSourceCreate(kCGEventSourceStateHIDSystemState);
            if (source == IntPtr.Zero) return;

            IntPtr down = CGEventCreateKeyboardEvent(source, MacEscapeKeyCode, true);
            IntPtr up = CGEventCreateKeyboardEvent(source, MacEscapeKeyCode, false);
            if (down != IntPtr.Zero) CGEventPost(kCGHIDEventTap, down);
            if (up != IntPtr.Zero) CGEventPost(kCGHIDEventTap, up);
            if (down != IntPtr.Zero) CFRelease(down);
            if (up != IntPtr.Zero) CFRelease(up);
            CFRelease(source);
        }
        catch
        {
        }
    }
}
