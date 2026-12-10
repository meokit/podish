using Podish.Core;
using Xunit;

namespace Fiberish.Tests.Podish;

public sealed class AndroidIdentityDelegationTests
{
    [Fact]
    public void DelegationRequiresBothTheBinderAndTheEnvironmentOptIn()
    {
        var previous = Environment.GetEnvironmentVariable("PODISH_ANDROID_STRICT_IDENTITY_CAPS");
        try
        {
            Environment.SetEnvironmentVariable("PODISH_ANDROID_STRICT_IDENTITY_CAPS", "1");

            // The environment alone must not enable the strict profile: the value is
            // handed to CredentialService alongside androidServices, and a guest
            // without the Android service set has nothing to delegate to. Before the
            // conjunction was restored this returned true for a binder-less request.
            Assert.False(ContainerRuntimeService.StrictIdentityCapabilitiesFor(androidBinder: false));
            Assert.True(ContainerRuntimeService.StrictIdentityCapabilitiesFor(androidBinder: true));

            Environment.SetEnvironmentVariable("PODISH_ANDROID_STRICT_IDENTITY_CAPS", null);
            Assert.False(ContainerRuntimeService.StrictIdentityCapabilitiesFor(androidBinder: true));
        }
        finally
        {
            Environment.SetEnvironmentVariable("PODISH_ANDROID_STRICT_IDENTITY_CAPS", previous);
        }
    }
}
