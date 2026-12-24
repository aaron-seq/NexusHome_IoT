namespace NexusHome.IoT.Core.Services.Interfaces;

public interface IAutomationRuleEngine
{
    Task EvaluateRulesAsync(CancellationToken cancellationToken = default);
}
