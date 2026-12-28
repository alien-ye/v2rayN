namespace ServiceLib.Tests.Services;

public class WebSettingsCompatibilityTests
{
    [Test]
    public async Task FutureSections_RoundTripWithoutChangingRuntimeOrJournal()
    {
        var path = Path.GetTempFileName();
        try
        {
            var file = new WebRouteSettingsFile(path);
            await File.WriteAllTextAsync(path, """
                {
                  // Simulate a newer client.
                  "MinimumMs": 23,
                  "Future": {"Rules":[1, null, {"Name":"private-extension"}]},
                  "Shortlist": {"RotationSlots": 3, "Version2": true},
                  "Journal": {"Domains": true, "Extra": null},
                  "AdaptivePeak": {"Next": [2, 3]},
                  "CircuitBreaker": {"FutureValue": 12345678901234567890},
                }
                """);
            await (await file.RefreshAsync()).Should().BeEqualTo(WebSettingsChange.Applied);
            await file.UnknownFields.Should().BeEqualTo(5);
            await file.Current.MinimumMs.Should().BeEqualTo(23);
            await file.Current.Shortlist.RotationSlots.Should().BeEqualTo(3);
            await file.Current.Journal.Domains.Should().BeTrue();
            await JsonSerializer.Serialize(file.Current).Contains("private-extension").Should().BeFalse();

            var edited = file.Current with { GainPercent = 12 };
            await (await file.SaveAsync(edited)).Should().BeTrue();
            var saved = JsonNode.Parse(await File.ReadAllTextAsync(path))!;
            await saved["Future"]!["Rules"]![2]!["Name"]!.ToString().Should().BeEqualTo("private-extension");
            await saved["Shortlist"]!["Version2"]!.GetValue<bool>().Should().BeTrue();
            await saved["Journal"]!.AsObject().ContainsKey("Extra").Should().BeTrue();
            await saved["AdaptivePeak"]!["Next"]![1]!.GetValue<int>().Should().BeEqualTo(3);
            await saved["CircuitBreaker"]!["FutureValue"]!.ToString().Should().BeEqualTo("12345678901234567890");
            var restarted = new WebRouteSettingsFile(path);
            await (await restarted.RefreshAsync()).Should().BeEqualTo(WebSettingsChange.Applied);
            await restarted.Current.Should().BeEqualTo(edited);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Test]
    public async Task Extensions_DoNotWakeWorkerAndSaveReadsLatestDiskValues()
    {
        var path = Path.GetTempFileName();
        try
        {
            var file = new WebRouteSettingsFile(path);
            await File.WriteAllTextAsync(path, """{"MinimumMs":25}""");
            await file.RefreshAsync();
            await file.Current.Journal.Should().BeEqualTo(new WebJournalSettings());
            await File.WriteAllTextAsync(path, """{"MinimumMs":25,"Future":true}""");
            await (await file.RefreshAsync()).Should().BeEqualTo(WebSettingsChange.None);
            await File.WriteAllTextAsync(path, """{"MinimumMs":25,"Journal":{"Extra":42}}""");
            await (await file.SaveAsync(file.Current with { MinimumMs = 28 })).Should().BeTrue();
            var saved = JsonNode.Parse(await File.ReadAllTextAsync(path))!;
            await saved.AsObject().ContainsKey("Future").Should().BeFalse();
            await saved["Journal"]!["Extra"]!.GetValue<int>().Should().BeEqualTo(42);
            await saved["MinimumMs"]!.GetValue<int>().Should().BeEqualTo(28);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Test]
    public async Task Extensions_DoNotMaskInvalidValuesOrOverwriteBrokenFiles()
    {
        var path = Path.GetTempFileName();
        try
        {
            var file = new WebRouteSettingsFile(path);
            await File.WriteAllTextAsync(path, """{"MinimumMs":31}""");
            await file.RefreshAsync();
            foreach (var text in new[] { """{"New":0,"Journal":{"RetentionDays":0}}""",
                """{"New":0,"HoldMinutes":"bad"}""", """{"Journal":{"Extra":1,"Extra":2}}""",
                """{"Next":{"Key":1,"Key":2}}""", """{"Next":""" })
            {
                await File.WriteAllTextAsync(path, text);
                await (await file.RefreshAsync()).Should().BeEqualTo(WebSettingsChange.Invalid);
                await file.Current.MinimumMs.Should().BeEqualTo(31);
            }
            await (await file.SaveAsync(new())).Should().BeFalse();
            await (await File.ReadAllTextAsync(path)).Should().BeEqualTo("""{"Next":""");
            var large = "{\"Next\":\"" + new string('a', 65500) + "\"}";
            await File.WriteAllTextAsync(path, large);
            await (await file.SaveAsync(new())).Should().BeFalse();
            await (await File.ReadAllTextAsync(path)).Should().BeEqualTo(large);
        }
        finally
        {
            File.Delete(path);
        }
    }
}
