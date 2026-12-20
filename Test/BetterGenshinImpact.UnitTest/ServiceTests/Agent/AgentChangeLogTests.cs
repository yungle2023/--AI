using BetterGenshinImpact.Service.Agent;

namespace BetterGenshinImpact.UnitTest.ServiceTests.Agent;

public class AgentChangeLogTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Append_SeparatesNewEntryFromUnterminatedOrDamagedLastLine(bool incomplete)
    {
        var path = Path.GetTempFileName();
        try
        {
            var old = incomplete ? "{\"Id\":" : """{"Id":"old","Changes":[{"Key":"autoPickConfig.pickKey"}]}""";
            File.WriteAllText(path, old);
            new AgentSettingsChangeLog(path).Append(new SettingChangeRecord
            {
                Id = "next", Changes = [new SettingChangeItem { Key = "autoPickConfig.pickKey" }]
            });
            var records = new AgentSettingsChangeLog(path).ReadAll(out var bad);
            Assert.Equal(incomplete ? 1 : 0, bad);
            Assert.Equal(incomplete ? 1 : 2, records.Count);
            Assert.Equal("next", records[^1].Id);
            Assert.StartsWith(old + "\n", File.ReadAllText(path));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void ReadAll_SkipsInvalidFieldsAndMasksLegacySecretsWithoutRewritingHistory()
    {
        var path = Path.GetTempFileName();
        try
        {
            const string history = """
                {"Id":"empty","Changes":null}
                {"Id":"bad","Changes":[null]}
                {"Id":"nokey","Changes":[{}]}
                {"Id":"duplicate","Changes":[{"Key":"a"},{"Key":"A"}]}
                {"Id":"legacy","Changes":[{"Key":"notificationConfig.telegramBotToken","Before":"old","After":"new"}]}
                """;
            File.WriteAllText(path, history);
            var record = Assert.Single(new AgentSettingsChangeLog(path).ReadAll(out var skipped));
            Assert.Equal(4, skipped);
            var field = Assert.Single(record.Changes);
            Assert.True(field.Secret);
            Assert.False(field.Indirect);
            Assert.Equal("***", (string?)field.Before);
            Assert.Equal("***", (string?)field.After);
            Assert.Equal(history, File.ReadAllText(path));
        }
        finally
        {
            File.Delete(path);
        }
    }
}
