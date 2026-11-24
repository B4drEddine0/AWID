using Awid.Runtime;

namespace Awid.Tests.Runtime;

public sealed class RequestValidatorTests
{
    private static StartRequest Valid(Func<StartRequest, StartRequest>? change = null)
    {
        var request = Rig.Request(Rig.A);
        return change is null ? request : change(request);
    }

    [Fact]
    public void A_well_formed_request_has_no_problems() => Assert.Empty(RequestValidator.Validate(Valid()));

    [Theory]
    [InlineData("")]
    [InlineData("--help")]
    [InlineData("../x")]
    [InlineData("0123456789ABCDEF0123456789ABCDEF")]
    public void Bad_deployment_ids_are_reported(string id) =>
        Assert.Contains(RequestValidator.Validate(Valid(r => r with { DeploymentId = id })), p => p.Contains("Deployment ID"));

    [Theory]
    [InlineData("deploy")]
    [InlineData("Admin")]
    [InlineData("a b")]
    [InlineData("")]
    public void Bad_or_reserved_names_are_reported(string name) =>
        Assert.NotEmpty(RequestValidator.Validate(Valid(r => r with { DeploymentName = name })));

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(65536)]
    public void Ports_outside_1_to_65535_are_reported(int port) =>
        Assert.Contains(RequestValidator.Validate(Valid(r => r with { Port = port })), p => p.Contains("Port"));

    [Theory]
    [InlineData("1")]
    [InlineData("65535")]
    public void Edge_ports_are_accepted(string port) =>
        Assert.Empty(RequestValidator.Validate(Valid(r => r with { Port = int.Parse(port) })));

    [Theory]
    [InlineData("")]
    [InlineData("image with space")]
    [InlineData("image\nnewline")]
    public void Bad_image_references_are_reported(string image) =>
        Assert.NotEmpty(RequestValidator.Validate(Valid(r => r with { ImageRef = image })));

    [Theory]
    [InlineData("health")]
    [InlineData("/health check")]
    [InlineData("/he\nalth")]
    public void Bad_health_check_paths_are_reported(string path) =>
        Assert.NotEmpty(RequestValidator.Validate(Valid(r => r with { HealthCheckPath = path })));

    [Fact]
    public void Environment_variable_names_must_be_identifiers()
    {
        var bad = Valid(r => r with { EnvVars = new Dictionary<string, string> { ["OK_NAME"] = "x", ["bad name"] = "y", ["1X"] = "z" } });
        Assert.Equal(2, RequestValidator.Validate(bad).Count(p => p.Contains("Environment variable name")));
    }
}
