using IPControl.Shared;

namespace IPControl.Agent;

internal interface IInputInjector
{
    string Name { get; }

    /// <summary>
    /// Probe whether this injector can operate on the current system.
    /// Returns true when the required platform libraries and permissions are available.
    /// </summary>
    Task<bool> ProbeAsync();

    Task ApplyAsync(InputPacket packet);
}

internal static class InputInjectorFactory
{
    public static IInputInjector Create(InputDiagnostics? diagnostics = null)
    {
        if (OperatingSystem.IsMacOS())
        {
            // Prefer the native CGEvent injector. Program probes it asynchronously during startup.
            return new NativeMacInputInjector(diagnostics);
        }

        return new LoggingInputInjector();
    }
}
