using System.Runtime.InteropServices;

namespace IPControl.Agent;

internal static class PrimaryScreenInfo
{
    public static (int Width, int Height) GetPrimaryScreenSize()
    {
        try
        {
            if (OperatingSystem.IsMacOS())
            {
                uint displayId = CGMainDisplayID();
                return ((int)CGDisplayPixelsWide(displayId).ToUInt32(), (int)CGDisplayPixelsHigh(displayId).ToUInt32());
            }
        }
        catch
        {
        }

        return (1440, 900);
    }

    private const string ApplicationServices = "/System/Library/Frameworks/ApplicationServices.framework/ApplicationServices";

    [DllImport(ApplicationServices)]
    private static extern uint CGMainDisplayID();

    [DllImport(ApplicationServices)]
    private static extern UIntPtr CGDisplayPixelsWide(uint display);

    [DllImport(ApplicationServices)]
    private static extern UIntPtr CGDisplayPixelsHigh(uint display);
}
