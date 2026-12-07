using WindowsGSM.Agent.Api;
using WindowsGSM.Engine.Services;

namespace WindowsGSM.Agent.Tests;

/// <summary>A Let's Encrypt certificate that isn't renewing shows in Health checks before it expires.</summary>
public class CertificateExpiryTests
{
    private static readonly DateTime Now = new(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void Nothing_while_there_is_time_then_a_warning_with_the_reason_then_a_failure()
    {
        Assert.Null(MachineEndpoints.CertificateExpiry(Now.AddDays(60), Now, null));

        var soon = MachineEndpoints.CertificateExpiry(Now.AddDays(10), Now, "connection refused on port 80");
        Assert.Equal(CheckStatus.Warning, soon!.Status);
        Assert.Contains("10 day(s) left", soon.Message);
        Assert.Contains("connection refused on port 80", soon.Message);

        Assert.Equal(CheckStatus.Fail, MachineEndpoints.CertificateExpiry(Now.AddHours(-1), Now, null)!.Status);
    }
}
