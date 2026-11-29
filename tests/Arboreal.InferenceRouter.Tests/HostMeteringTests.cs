namespace Arboreal.InferenceRouter.Tests;

public sealed class HostMeteringTests
{
    private const string Engine = """
        [engine.fixture]
        kind = "openai-compatible"
        endpoint = "http://127.0.0.1:9/v1"
        metering_host = "lab"
        """;
    private const string Host = "[host.metering]\nlab = \"unmetered\"\n";

    [Fact]
    public void JsonAndTomlResolveTheSameHostAndProtectRetainedRoutesOnReload()
    {
        var toml = RouterConfigLoader.LoadForReload(Host + Engine, "fixture.toml");
        const string json = """
            {"host":{"metering":{"lab":"unmetered"}},"engine":{"fixture":{
            "kind":"openai-compatible","endpoint":"http://127.0.0.1:9/v1","metering_host":"lab"}}}
            """;
        var config = RouterConfigLoader.Load(json, isJson: true);
        Assert.Equal(HostMetering.Unmetered, config.ResolveMetering(config.Engines["fixture"]));
        Assert.Equal(HostMetering.Unmetered, toml.Config.ResolveMetering(toml.Config.Engines["fixture"]));
        var changed = RouterConfigLoader.LoadForReload(Host.Replace("unmetered", "metered", StringComparison.Ordinal) + Engine, "fixture.toml");
        Assert.Equal(ConfigReloadStatus.RestartRequired, toml.Compare(changed, out _, out _));
        var renamed = RouterConfigLoader.LoadForReload((Host + Engine).Replace("lab", "peer", StringComparison.Ordinal), "fixture.toml");
        Assert.Equal(ConfigReloadStatus.RestartRequired, toml.Compare(renamed, out _, out _));
    }

    private const string UnboundEngine = "[engine.fixture]\nkind = \"openai-compatible\"\nendpoint = \"http://127.0.0.1:9/v1\"\n";

    [Theory]
    [InlineData("[host.metering]\nlab = \"free\"\n", "host.metering")]
    [InlineData("[host.metering]\nlab = true\n", "host.metering")]
    [InlineData("[host.metering]\nlab = \"unmetered\"\nLab = \"metered\"\n", "metering host names")]
    [InlineData("[host.metering]\nlab = \"unmetered\"\nlab = \"metered\"\n", "lab")]
    [InlineData("[HOST.metering]\nlab = \"unmetered\"\n", "host")]
    public void InvalidTomlHostDeclarationsFail(string declarations, string diagnostic)
    {
        Assert.Single(RouterConfigLoader.Load(Host + UnboundEngine).Engines);
        var error = Assert.Throws<RouterConfigException>(() => RouterConfigLoader.Load(declarations + UnboundEngine));
        Assert.Contains(diagnostic, error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("""{"lab":"unmetered","lab":"metered"}""", "host: duplicate JSON configuration property")]
    [InlineData("""{"lab":"free"}""", "host.metering")]
    [InlineData("""{"lab":null}""", "host.metering")]
    [InlineData("null", "host.metering")]
    public void InvalidJsonHostDeclarationsFail(string value, string diagnostic)
    {
        static string Config(string policy) =>
            """{"engine":{"fixture":{"kind":"openai-compatible","endpoint":"http://127.0.0.1:9/v1"}},"host":{"metering":""" + policy + "}}";
        Assert.Single(RouterConfigLoader.Load(Config("""{"lab":"unmetered"}"""), isJson: true).Engines);
        var error = Assert.Throws<RouterConfigException>(() => RouterConfigLoader.Load(Config(value), isJson: true));
        Assert.Contains(diagnostic, error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void MissingHostReferenceNamesTheEngineField()
    {
        Assert.Single(RouterConfigLoader.Load(Host + Engine).Engines);
        var error = Assert.Throws<RouterConfigException>(() => RouterConfigLoader.Load(Engine));
        Assert.Contains("engine.fixture.metering_host", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AnUnmeteredHostCannotDeclareChargeEvidence()
    {
        const string accounting = """

            [engine.fixture.accounting]
            charge = { source = "header", name = "X-Fixture-Cost", unit = "microusd", currency = "USD" }
            """;
        Assert.Throws<RouterConfigException>(() => RouterConfigLoader.Load(Host + Engine + accounting));
    }

    [Fact]
    public void ProgrammaticRouteReferencesMustIdentifyADeclaredHost()
    {
        var definition = new EngineDefinition { Name = "local", Endpoint = new("http://127.0.0.1:9"), MeteringHost = "missing" };
        var config = new RouterConfig { Engines = new Dictionary<string, EngineDefinition> { ["local"] = definition } };
        Assert.Throws<RouterConfigException>(() => config.ValidateLifecycleTopology());
        var invalid = new RouterConfig { MeteringHosts = new Dictionary<string, HostMetering> { ["lab"] = (HostMetering)99 } };
        Assert.Throws<RouterConfigException>(() => invalid.ValidateLifecycleTopology());
    }
}
