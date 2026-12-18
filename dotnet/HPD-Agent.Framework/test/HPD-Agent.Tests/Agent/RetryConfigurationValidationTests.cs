using HPD.Agent.Validation;

namespace HPD.Agent.Tests.Configuration;

public sealed class RetryConfigurationValidationTests
{
    [Fact]
    public void Validate_UsesScopeSpecificRetryPaths()
    {
        var config = new AgentConfig
        {
            Name = "Retry Validation",
            Resilience = new ResilienceConfig
            {
                Retry = new RetryPolicySection
                {
                    ModelRetries = new() { MaxRetries = -1 },
                    FunctionRetries = new()
                    {
                        RetryDelay = TimeSpan.FromMilliseconds(-1),
                        Exclude = new()
                        {
                            Functions = ["", "Duplicate", "Duplicate"]
                        }
                    }
                }
            }
        };

        var errors = AgentConfigValidator.Validate(config);

        Assert.Contains(errors, error =>
            error.Contains("resilience.retry.modelRetries.MaxRetries", StringComparison.Ordinal));
        Assert.Contains(errors, error =>
            error.Contains("resilience.retry.functionRetries.RetryDelay", StringComparison.Ordinal));
        Assert.Contains(errors, error =>
            error.Contains("resilience.retry.functionRetries.exclude.functions", StringComparison.Ordinal) &&
            error.Contains("Duplicate", StringComparison.Ordinal));
    }

    [Fact]
    public void Validate_RejectsEmptyAndDuplicateActionSelectors()
    {
        var config = new AgentConfig
        {
            Name = "Retry Validation",
            Resilience = new ResilienceConfig
            {
                Retry = new RetryPolicySection
                {
                    FunctionRetries = new()
                    {
                        Exclude = new()
                        {
                            Actions =
                            [
                                new ActionRetryExclusion(),
                                new ActionRetryExclusion
                                {
                                    Function = "Files",
                                    Action = "delete"
                                },
                                new ActionRetryExclusion
                                {
                                    Function = "Files",
                                    Action = "delete"
                                }
                            ]
                        }
                    }
                }
            }
        };

        var errors = AgentConfigValidator.Validate(config);

        Assert.Contains(errors, error =>
            error.Contains("actions[0].function", StringComparison.Ordinal));
        Assert.Contains(errors, error =>
            error.Contains("actions[0].action", StringComparison.Ordinal));
        Assert.Contains(errors, error =>
            error.Contains("actions[2]", StringComparison.Ordinal) &&
            error.Contains("duplicates", StringComparison.Ordinal));
    }

    [Fact]
    public void Validate_RejectsInvalidPermissionOverrides()
    {
        var config = new AgentConfig
        {
            Name = "Permission Validation",
            Security = new AgentSecuritySettings
            {
                PermissionOverrides =
                [
                    new(new HPD.Agent.Permissions.PermissionOverrideSelector(), true),
                    new(new HPD.Agent.Permissions.PermissionOverrideSelector("Delete"), true),
                    new(new HPD.Agent.Permissions.PermissionOverrideSelector("Delete"), false)
                ]
            }
        };

        var errors = AgentConfigValidator.Validate(config);

        Assert.Contains(errors, error => error.StartsWith("security.permissionOverrides[0].selector", StringComparison.Ordinal));
        Assert.Contains(errors, error =>
            error.StartsWith("security.permissionOverrides[2].selector", StringComparison.Ordinal) &&
            error.Contains("duplicates", StringComparison.Ordinal));
        Assert.DoesNotContain(errors, error => error.StartsWith("security.permissionOverrides[1]", StringComparison.Ordinal));
    }
}
