using System.Text.Json;
using Acp.Protocol;

namespace Acp.Tests;

public class ContractTests
{
    [Test]
    public async Task New_tags_and_unknown_payloads_survive_with_an_explicit_unknown_case()
    {
        const string input = """
            {"sessionId":"s","update":{"vendor":{"n":1},"sessionUpdate":"future_kind","_meta":{"why":"new"}}}
            """;
        var type = AcpJson.Default.SessionNotification;
        var parsed = JsonSerializer.Deserialize(input, type)!;
        await Assert.That(parsed.Update is UnknownSessionUpdate { Discriminator: "future_kind" }).IsTrue();
        var result = JsonSerializer.SerializeToElement(parsed, type);
        await Assert.That(JsonElement.DeepEquals(result, JsonElement.Parse(input))).IsTrue();
    }

    [Test]
    public async Task Request_config_values_have_distinct_boolean_and_select_forms()
    {
        var type = AcpJson.Default.SetSessionConfigOptionRequest;
        var select = new SetSessionConfigOptionRequest { SessionId = "s", ConfigId = "x", Value = "true" };
        var toggle = select with { Value = true };
        var a = JsonSerializer.SerializeToElement(select, type);
        var b = JsonSerializer.SerializeToElement(toggle, type);
        await Assert.That(a.TryGetProperty("type", out _)).IsFalse();
        await Assert.That(a.GetProperty("value").GetString()).IsEqualTo("true");
        await Assert.That(b.GetProperty("type").GetString()).IsEqualTo("boolean");
        await Assert.That(b.GetProperty("value").GetBoolean()).IsTrue();
        await Assert.That(b.Deserialize(type)!.Value is bool flag && flag).IsTrue();
    }

    [Test]
    public async Task Model_catalog_preserves_nested_metadata_without_inventing_select_metadata()
    {
        const string json = """
            {"sessionId":"s","update":{"sessionUpdate":"config_option_update","configOptions":[
              {"type":"select","id":"model","name":"Model","currentValue":"m","options":[
                {"value":"m","name":"M","_meta":{"vendor":{"effortLevels":["high"]}}}]}]}}
            """;
        var type = AcpJson.Default.SessionNotification;
        var message = JsonSerializer.Deserialize(json, type)!;
        if (message.Update is not ConfigOptionUpdate catalog ||
            catalog.ConfigOptions.Single() is not SessionConfigSelect select)
            throw new InvalidDataException("Expected a select in the configuration update.");
        var option = select.Options[0].Deserialize(AcpJson.Default.SessionConfigSelectOption)!;
        var level = option.Meta!.Value.GetProperty("vendor").GetProperty("effortLevels")[0];
        await Assert.That(level.GetString()).IsEqualTo("high");
        var output = JsonSerializer.SerializeToElement(message, type);
        await Assert.That(JsonElement.DeepEquals(JsonElement.Parse(json), output)).IsTrue();
    }
}
