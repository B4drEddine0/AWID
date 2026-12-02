using Awid.Runtime;
using Microsoft.Extensions.Configuration;

namespace Awid.Tests.Runtime;

/// <summary>
/// The six capacity settings fail CLOSED: there are no default numbers, the default mode is Enforced, and a setting that is missing, misspelled, zero, negative, not finite or
/// not a number never lets a deployment in - it either refuses every admission (naming the setting) or stops the Runtime Manager from starting. See also
/// <see cref="CapacityTests"/> (each setting missing, the testing mode) and <c>PackagingTests</c> (the installer refuses the testing mode without an explicit flag).
/// </summary>
public sealed class CapacityConfigurationSafetyTests
{
    private static string Id(int n) => n.ToString("x8") + new string((char)48, 24);

    /// <summary>The revised proposal for the Deploy VM, with one setting replaced.</summary>
    private static void ProposalWith(RuntimeOptions o, string field, double? value)
    {
        o.CapacityMode = CapacityMode.Enforced;
        o.Capacity = new CapacityOptions { MaxTenants = 12, MaxTotalMemoryMb = 4096, MaxTotalCpuCores = 1.5, MaxTotalDiskMb = 24_576, MaxImageSizeMb = 2048, MaxTotalImageStorageMb = 49_152 };
        switch (field)
        {
            case nameof(CapacityOptions.MaxTenants): o.Capacity.MaxTenants = value is null ? null : (int)value; break;
            case nameof(CapacityOptions.MaxTotalMemoryMb): o.Capacity.MaxTotalMemoryMb = value is null ? null : (long)value; break;
            case nameof(CapacityOptions.MaxTotalCpuCores): o.Capacity.MaxTotalCpuCores = value; break;
            case nameof(CapacityOptions.MaxTotalDiskMb): o.Capacity.MaxTotalDiskMb = value is null ? null : (long)value; break;
            case nameof(CapacityOptions.MaxImageSizeMb): o.Capacity.MaxImageSizeMb = value is null ? null : (long)value; break;
            case nameof(CapacityOptions.MaxTotalImageStorageMb): o.Capacity.MaxTotalImageStorageMb = value is null ? null : (long)value; break;
            default: throw new ArgumentException(field);
        }
    }

    public static TheoryData<string, double?> InvalidValues()
    {
        var data = new TheoryData<string, double?>();
        foreach (var field in new[] { "MaxTenants", "MaxTotalMemoryMb", "MaxTotalCpuCores", "MaxTotalDiskMb", "MaxImageSizeMb", "MaxTotalImageStorageMb" })
            foreach (var value in new double?[] { null, 0, -1 })
                data.Add(field, value);
        data.Add("MaxTotalCpuCores", double.NaN);
        data.Add("MaxTotalCpuCores", double.PositiveInfinity);
        data.Add("MaxTotalCpuCores", double.NegativeInfinity);
        return data;
    }

    [Theory]
    [MemberData(nameof(InvalidValues))]
    public async Task One_missing_or_invalid_setting_refuses_every_deployment_names_the_setting_and_creates_nothing(string field, double? value)
    {
        var rig = new Rig(o => ProposalWith(o, field, value));

        var ex = await Assert.ThrowsAsync<CapacityException>(() => rig.Deployments.StartAsync(Rig.Request(Id(1), "app-1") with { MemoryMb = 256, CpuCores = 0.1, DiskMb = 512 }, default));

        Assert.Contains(field, ex.Message);
        Assert.Contains("no tenant is admitted", ex.Message);
        Assert.Empty(rig.Mutations);   // refused before Docker was asked to create anything
    }

    [Fact]
    public void With_no_configuration_at_all_the_mode_is_Enforced_and_all_six_settings_are_missing()
    {
        var o = new RuntimeOptions();
        Assert.Equal(CapacityMode.Enforced, o.CapacityMode);
        Assert.Equal(["MaxTenants", "MaxTotalMemoryMb", "MaxTotalCpuCores", "MaxTotalDiskMb", "MaxImageSizeMb", "MaxTotalImageStorageMb"], o.Capacity.Missing());
    }

    private static RuntimeOptions Bind(Dictionary<string, string?> values) =>
        new ConfigurationBuilder().AddInMemoryCollection(values).Build().GetSection("Runtime").Get<RuntimeOptions>() ?? new RuntimeOptions();

    [Theory]
    [InlineData("Runtime:Capacity:MaxTotalMemoryMb", "4 GB")]
    [InlineData("Runtime:Capacity:MaxTotalCpuCores", "1,5")]
    [InlineData("Runtime:Capacity:MaxTenants", "twelve")]
    [InlineData("Runtime:CapacityMode", "Unlimited")]
    public void A_value_that_is_not_a_number_stops_the_runtime_from_starting_instead_of_being_ignored(string key, string value)
    {
        // The options are bound when the Runtime Manager starts; a value that cannot be read is an error there, never a silent default.
        Assert.ThrowsAny<InvalidOperationException>(() => Bind(new() { [key] = value }));
    }

    [Fact]
    public void A_misspelled_setting_is_simply_missing_so_nothing_is_admitted()
    {
        var o = Bind(new()
        {
            ["Runtime:Capacity:MaxTenants"] = "12", ["Runtime:Capacity:MaxTotalMemory"] = "4096",   // misspelled: no "Mb"
            ["Runtime:Capacity:MaxTotalCpuCores"] = "1.5", ["Runtime:Capacity:MaxTotalDiskMb"] = "24576",
            ["Runtime:Capacity:MaxImageSizeMb"] = "2048", ["Runtime:Capacity:MaxTotalImageStorageMb"] = "49152",
        });
        Assert.Equal(CapacityMode.Enforced, o.CapacityMode);
        Assert.Equal(["MaxTotalMemoryMb"], o.Capacity.Missing());
    }

    [Fact]
    public void The_proposal_spelled_as_the_deploy_vm_writes_it_binds_completely()
    {
        var o = Bind(new()
        {
            ["Runtime:Capacity:MaxTenants"] = "12", ["Runtime:Capacity:MaxTotalMemoryMb"] = "4096", ["Runtime:Capacity:MaxTotalCpuCores"] = "1.5",
            ["Runtime:Capacity:MaxTotalDiskMb"] = "24576", ["Runtime:Capacity:MaxImageSizeMb"] = "2048", ["Runtime:Capacity:MaxTotalImageStorageMb"] = "49152",
        });
        Assert.Empty(o.Capacity.Missing());
        Assert.Equal((12, 4096L, 1.5, 24_576L), (o.Capacity.MaxTenants, o.Capacity.MaxTotalMemoryMb, o.Capacity.MaxTotalCpuCores, o.Capacity.MaxTotalDiskMb));
    }
}
