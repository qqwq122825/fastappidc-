using Node.Engine;
namespace Node.Engine.Verification;

/// <summary>Local simulation only. Replace this class via IDeviceRegistrar.</summary>
public sealed class MockDeviceRegistrar : IDeviceRegistrar
{
    public async Task<RegisteredDevice> RegisterAsync(DeviceRegistrationRequest request, CancellationToken token)
    {
        var delay=Random.Shared.Next(1000,3001);
        if(request.Stages is { } stages)await stages.RunAsync("设备注册",ct=>Task.Delay(delay,ct),token);
        else await Task.Delay(delay,token);
        return new("baseid-"+Guid.NewGuid().ToString("N"),DateTimeOffset.UtcNow);
    }
    public Task RetireAsync(RegisteredDevice device,CancellationToken token)=>Task.CompletedTask;
}
