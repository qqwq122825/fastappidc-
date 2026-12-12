using Node.Engine.Verification;

namespace RealTaskCheck;

/// <summary>离线占位设备注册器：不联网，返回本地虚构设备，仅用于自证引擎链路。</summary>
internal sealed class MockDeviceRegistrar : IDeviceRegistrar
{
    private int counter;
    public Task<RegisteredDevice> RegisterAsync(DeviceRegistrationRequest request, CancellationToken token)
    {
        var n = Interlocked.Increment(ref counter);
        return Task.FromResult(new RegisteredDevice(
            Id: (100000 + n).ToString(), CreatedUtc: DateTimeOffset.UtcNow.AddDays(30), Model: "iPhone15,2", OsVersion: "18.2"));
    }
    public Task RetireAsync(RegisteredDevice device, CancellationToken token) => Task.CompletedTask;
}
