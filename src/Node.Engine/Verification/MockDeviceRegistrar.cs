namespace Node.Engine.Verification;

/// <summary>Local simulation only. Replace this class via IDeviceRegistrar.</summary>
public sealed class MockDeviceRegistrar : IDeviceRegistrar
{
    public async Task<RegisteredDevice> RegisterAsync(DeviceRegistrationRequest request, CancellationToken token)
    {
        await Task.Delay(Random.Shared.Next(1000,3001),token);
        return new("baseid-"+Guid.NewGuid().ToString("N"),DateTimeOffset.UtcNow);
    }
    public Task RetireAsync(RegisteredDevice device,CancellationToken token)=>Task.CompletedTask;
}
