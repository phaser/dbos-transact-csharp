namespace Dbos.Transact.Database;

/// <summary>
/// A workflow's name, class and instance, as a queue's claim matches them against a row's <c>name</c>,
/// <c>class_name</c> and <c>config_name</c>: component by component and exactly, with a missing component the same as
/// "" (as the registry treats a missing instance). The components are never joined into one string, where
/// <c>"A/B"</c> + <c>"C"</c> and <c>"A"</c> + <c>"B/C"</c> would meet.
/// </summary>
public sealed record WorkflowKey(string WorkflowName, string ClassName, string InstanceName)
{
    /// <summary>The key of these components, each null one as "".</summary>
    public static WorkflowKey Of(string? workflowName, string? className, string? instanceName) =>
        new(workflowName ?? string.Empty, className ?? string.Empty, instanceName ?? string.Empty);
}
