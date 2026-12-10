using Node.Engine;
using Node.Engine.Verification;
namespace OfflineFixtures;
internal static class OfflineWorkspace
{
    internal static DataFileWorkspace Create(string dataRoot, IDeviceRegistrar? deviceRegistrar = null,
        IAccountVerifier? accountVerifier = null, bool ephemeralHistory = false)
        => new(dataRoot, deviceRegistrar ?? new MockDeviceRegistrar(), accountVerifier ?? new MockAccountVerifier(), ephemeralHistory);
}
