using IPControl.Shared;

namespace IPControl.Agent;

internal sealed class LoggingInputInjector : IInputInjector
{
    public string Name => "Log only";

    public Task<bool> ProbeAsync()
    {
        // The logging injector always works — it's a fallback.
        return Task.FromResult(true);
    }

    public Task ApplyAsync(InputPacket packet)
    {
        if (packet.Kind != InputPacketKind.MouseMove)
        {
            Console.WriteLine($"{packet.Kind}: key={packet.KeyCode} scan={packet.ScanCode} button={packet.Button} down={packet.IsDown} wheel={packet.WheelDelta}");
        }

        return Task.CompletedTask;
    }
}
